using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using CrossSvn.Core.Models;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// TortoiseSVN-style Multi-Step Merge Wizard (`docs/优化1/优化1.md`):
/// Step 1 (`image-1.png`): Select Merge Type — `合并一个版本范围(R)` vs `合并两个不同的树(T)`
/// Step 2A (`image.png`): Merge a range of revisions (`所有版本(R)` vs `指定(a)范围` + `显示日志(L)`, NO reverse merge, WC dirty warning + `显示日志(O)`)
/// Step 2B (`image-3.png`): Merge two different trees (`起始` URL + HEAD/Rev + `显示日志(L)`, `结束` URL + HEAD/Rev + `显示日志(O)`, WC + `显示日志(G)`)
/// Step 3: Merge Options (Depth, `--ignore-ancestry`, `--record-only`, `测试合并(T)` Dry-run & `合并(M)` Execute)
/// </summary>
public sealed class MergeWizardWindow : Window
{
    private readonly string _targetWcPath;
    private string _repoRootUrl = string.Empty;
    private int _wizardStep; // 0 = Type Selection, 1 = Range or TwoTrees Config, 2 = Merge Options & Execute

    // Header banner elements
    private readonly TextBlock _headerTitleText;
    private readonly TextBlock _headerSubtitleText;
    private readonly Border _stepContentHost;

    // Step 0: Merge Type Radios
    private readonly RadioButton _radioRangeMode;
    private readonly RadioButton _radioTwoTreesMode;
    private readonly Control _step0Page;

    // Step 1A: Merge a Range of Revisions (`image.png` - without reverse merge)
    private readonly AutoCompleteBox _rangeSourceUrlBox;
    private readonly RadioButton _radioAllRevs;
    private readonly RadioButton _radioSpecificRange;
    private readonly TextBox _rangeSpecBox;
    private readonly Button _rangePickLogsBtn;
    private readonly Border _wcDirtyWarning1;
    private readonly Control _step1RangePage;

    // Step 1B: Merge Two Different Trees (`image-3.png`)
    private readonly AutoCompleteBox _treeFromUrlBox;
    private readonly RadioButton _treeFromHeadRadio;
    private readonly RadioButton _treeFromRevRadio;
    private readonly TextBox _treeFromRevBox;
    private readonly AutoCompleteBox _treeToUrlBox;
    private readonly RadioButton _treeToHeadRadio;
    private readonly RadioButton _treeToRevRadio;
    private readonly TextBox _treeToRevBox;
    private readonly Border _wcDirtyWarning2;
    private readonly Control _step1TwoTreesPage;

    // Step 2: Merge Options & Summary
    private readonly TextBlock _mergeSummaryText;
    private readonly ComboBox _depthCombo;
    private readonly CheckBox _ignoreAncestryCheck;
    private readonly CheckBox _recordOnlyCheck;
    private readonly Control _step2OptionsPage;

    // Bottom Navigation Buttons
    private readonly Button _dryRunBtn;
    private readonly Button _backBtn;
    private readonly Button _nextOrMergeBtn;
    private readonly Button _cancelBtn;

    public MergeWizardWindow(string targetWorkingCopyPath)
    {
        _targetWcPath = Path.GetFullPath(targetWorkingCopyPath);
        Title = $"合并 - CrossSVN - {_targetWcPath}";
        Width = 650;
        Height = 520;
        MinWidth = 580;
        MinHeight = 470;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var recentUrls = AppRuntime.Instance.Config.Current.RecentRepositoryUrls;

        // Top White Wizard Header Banner (matching image-1.png / image.png / image-3.png)
        _headerTitleText = new TextBlock
        {
            Text = "合并类型",
            FontSize = 13.5,
            FontWeight = FontWeight.Bold
        };
        _headerSubtitleText = new TextBlock
        {
            Text = "选择合并类型",
            FontSize = 12,
            Margin = new Thickness(18, 3, 0, 0)
        };

        var headerBanner = BuildWizardHeaderBanner();

        // --- Step 0: Merge Type Selection (`image-1.png`) ---
        _radioRangeMode = new RadioButton
        {
            Content = "合并一个版本范围(R)",
            GroupName = "MergeWizardType",
            IsChecked = true,
            FontWeight = FontWeight.Medium
        };
        _radioTwoTreesMode = new RadioButton
        {
            Content = "合并两个不同的树(T)",
            GroupName = "MergeWizardType",
            FontWeight = FontWeight.Medium
        };
        _step0Page = BuildStep0TypePage();

        // --- Step 1A: Merge Revision Range (`image.png`, NO reverse merge) ---
        _rangeSourceUrlBox = new AutoCompleteBox
        {
            ItemsSource = recentUrls,
            FilterMode = AutoCompleteFilterMode.Contains,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Watermark = "输入或选择合并的源分支/主干 URL..."
        };
        _radioAllRevs = new RadioButton
        {
            Content = "所有版本(R)",
            GroupName = "MergeRangeScope",
            IsChecked = false
        };
        _radioSpecificRange = new RadioButton
        {
            Content = "指定(a)范围",
            GroupName = "MergeRangeScope",
            IsChecked = true,
            VerticalAlignment = VerticalAlignment.Center
        };
        _rangeSpecBox = new TextBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Watermark = "如: 4-7,9,11,15-HEAD（留空则合并所有未合入版本）"
        };
        _rangeSpecBox.TextChanged += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_rangeSpecBox.Text) && _radioSpecificRange.IsChecked != true)
                _radioSpecificRange.IsChecked = true;
        };
        _radioAllRevs.IsCheckedChanged += (_, _) =>
        {
            bool specific = _radioSpecificRange.IsChecked == true;
            _rangeSpecBox.IsEnabled = specific;
        };

        _rangePickLogsBtn = UiKit.MakeButton("显示日志(L)", async (_, _) => await OpenRangeLogPickerAsync());
        _rangePickLogsBtn.MinWidth = 96;

        _wcDirtyWarning1 = BuildDirtyWcWarningBanner();
        _step1RangePage = BuildStep1RangePage();

        // --- Step 1B: Merge Two Different Trees (`image-3.png`) ---
        _treeFromUrlBox = new AutoCompleteBox
        {
            ItemsSource = recentUrls,
            FilterMode = AutoCompleteFilterMode.Contains,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _treeFromHeadRadio = new RadioButton { Content = "最新版本(H)", GroupName = "TreeFromRev", IsChecked = true };
        _treeFromRevRadio = new RadioButton { Content = "版本(R)", GroupName = "TreeFromRev", VerticalAlignment = VerticalAlignment.Center };
        _treeFromRevBox = new TextBox { Width = 125, IsEnabled = false };
        _treeFromHeadRadio.IsCheckedChanged += (_, _) => _treeFromRevBox.IsEnabled = _treeFromRevRadio.IsChecked == true;
        _treeFromRevBox.TextChanged += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_treeFromRevBox.Text))
                _treeFromRevRadio.IsChecked = true;
        };

        _treeToUrlBox = new AutoCompleteBox
        {
            ItemsSource = recentUrls,
            FilterMode = AutoCompleteFilterMode.Contains,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _treeToHeadRadio = new RadioButton { Content = "最新版本(E)", GroupName = "TreeToRev", IsChecked = true };
        _treeToRevRadio = new RadioButton { Content = "版本(V)", GroupName = "TreeToRev", VerticalAlignment = VerticalAlignment.Center };
        _treeToRevBox = new TextBox { Width = 125, IsEnabled = false };
        _treeToHeadRadio.IsCheckedChanged += (_, _) => _treeToRevBox.IsEnabled = _treeToRevRadio.IsChecked == true;
        _treeToRevBox.TextChanged += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_treeToRevBox.Text))
                _treeToRevRadio.IsChecked = true;
        };

        _wcDirtyWarning2 = BuildDirtyWcWarningBanner();
        _step1TwoTreesPage = BuildStep1TwoTreesPage();

        // --- Step 2: Merge Options & Summary ---
        _mergeSummaryText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12
        };
        _depthCombo = new ComboBox
        {
            ItemsSource = new[]
            {
                "工作副本深度 (Working copy)",
                "完全递归 (Infinity)",
                "仅直接子节点 (Immediates)",
                "仅文件子节点 (Files)",
                "仅此目录自身 (Empty)"
            },
            SelectedIndex = 0,
            Width = 240
        };
        _ignoreAncestryCheck = new CheckBox
        {
            Content = "忽略祖先关系 (--ignore-ancestry，忽略合并追踪历史直接对比差异)"
        };
        _recordOnlyCheck = new CheckBox
        {
            Content = "仅记录合并属性而不修改文件内容 (--record-only，手动标记版本已合并)"
        };
        _step2OptionsPage = BuildStep2OptionsPage();

        _stepContentHost = new Border
        {
            Padding = new Thickness(14, 10, 14, 8),
            Child = _step0Page
        };

        // --- Bottom Wizard Bar ---
        _dryRunBtn = UiKit.MakeButton("测试合并(T)", async (_, _) => await ExecuteMergeAsync(dryRun: true));
        _dryRunBtn.MinWidth = 92;
        _dryRunBtn.IsVisible = false;

        _backBtn = UiKit.MakeButton("< 后退(B)", (_, _) => GoBackStep());
        _backBtn.MinWidth = 86;

        _nextOrMergeBtn = UiKit.MakePrimaryButton("下一步(N) >", async (_, _) => await GoNextOrExecuteAsync());
        _nextOrMergeBtn.MinWidth = 92;

        _cancelBtn = UiKit.MakeButton("取消", (_, _) => Close());
        _cancelBtn.MinWidth = 82;

        var bottomWizardBar = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(14, 10),
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                Children =
                {
                    _dryRunBtn,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        Children = { _backBtn, _nextOrMergeBtn, _cancelBtn },
                        [Grid.ColumnProperty] = 2
                    }
                }
            }
        };
        bottomWizardBar[!Border.BorderBrushProperty] = new DynamicResourceExtension("GroupBoxBorderBrush");

        Content = new DockPanel
        {
            Children =
            {
                new Panel { Children = { headerBanner }, [DockPanel.DockProperty] = Dock.Top },
                new Panel { Children = { bottomWizardBar }, [DockPanel.DockProperty] = Dock.Bottom },
                new ScrollViewer
                {
                    VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                    Content = _stepContentHost
                }
            }
        };

        UpdateWizardStepVisuals();
        Opened += async (_, _) => await PreFillDefaultsAndCheckDirtyAsync();
    }

    private Border BuildWizardHeaderBanner()
    {
        Control iconVisual = new Panel { Width = 36, Height = 36 };
        try
        {
            var asmName = typeof(App).Assembly.GetName().Name ?? "CrossSVN";
            var uri = new Uri($"avares://{asmName}/Assets/Icons/merge.ico");
            if (AssetLoader.Exists(uri))
            {
                using var stream = AssetLoader.Open(uri);
                iconVisual = new Image
                {
                    Source = new Bitmap(stream),
                    Width = 38,
                    Height = 38,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }
        }
        catch
        {
            // Ignore icon load fallback
        }

        var banner = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(18, 12),
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                Children =
                {
                    new StackPanel
                    {
                        VerticalAlignment = VerticalAlignment.Center,
                        Children = { _headerTitleText, _headerSubtitleText }
                    },
                    new Border { Child = iconVisual, [Grid.ColumnProperty] = 1 }
                }
            }
        };
        banner[!Border.BackgroundProperty] = new DynamicResourceExtension("InputBgBrush");
        banner[!Border.BorderBrushProperty] = new DynamicResourceExtension("GroupBoxBorderBrush");
        return banner;
    }

    private Control BuildStep0TypePage()
    {
        var inner = new StackPanel
        {
            Spacing = 22,
            Margin = new Thickness(10, 12, 10, 20),
            Children =
            {
                new StackPanel
                {
                    Spacing = 5,
                    Children =
                    {
                        _radioRangeMode,
                        new TextBlock
                        {
                            Text = "这个方法适用于你已经在分支(或主干)提交了版本，要合并这些修改到不同分支的场合。",
                            TextWrapping = TextWrapping.Wrap,
                            Margin = new Thickness(22, 0, 0, 0),
                            Opacity = 0.9
                        }
                    }
                },
                new StackPanel
                {
                    Spacing = 5,
                    Children =
                    {
                        _radioTwoTreesMode,
                        new TextBlock
                        {
                            Text = "此方法适用于合并两个分支的差异到工作副本",
                            TextWrapping = TextWrapping.Wrap,
                            Margin = new Thickness(22, 0, 0, 0),
                            Opacity = 0.9
                        }
                    }
                }
            }
        };

        return UiKit.MakeGroupBox("合并类型", inner, padding: new Thickness(12, 16, 12, 24));
    }

    private Control BuildStep1RangePage()
    {
        var browseSrcBtn = UiKit.MakeButton("...", async (_, _) =>
        {
            var picked = await BrowseRepositoryUrlAsync(_rangeSourceUrlBox.Text);
            if (!string.IsNullOrEmpty(picked))
                _rangeSourceUrlBox.Text = picked;
        });
        browseSrcBtn.MinWidth = 34;
        browseSrcBtn.Padding = new Thickness(6, 2);

        var urlGroup = UiKit.MakeGroupBox(
            "合并的源 URL(F)",
            new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                Children =
                {
                    _rangeSourceUrlBox,
                    new Border { Margin = new Thickness(6, 0, 0, 0), Child = browseSrcBtn, [Grid.ColumnProperty] = 1 }
                }
            });

        // Note: Per `优化1.md`, reverse merge (`反向合并`) is intentionally omitted.
        var rangeGroup = UiKit.MakeGroupBox(
            "将要合并的修改版本范围",
            new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    _radioAllRevs,
                    new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                        Children =
                        {
                            new Border { Margin = new Thickness(0, 0, 12, 0), Child = _radioSpecificRange },
                            new Border { Child = _rangeSpecBox, [Grid.ColumnProperty] = 1 },
                            new Border { Margin = new Thickness(8, 0, 0, 0), Child = _rangePickLogsBtn, [Grid.ColumnProperty] = 2 }
                        }
                    },
                    new TextBlock
                    {
                        Text = "使用日志对话框来选择您想要合并的版本，或输入要合并的版本号，以逗号分隔。可以通过短划线来指定版本号范围。",
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 4, 0, 0),
                        Opacity = 0.9
                    },
                    new TextBlock
                    {
                        Text = "例如: 4-7,9,11,15-HEAD",
                        Opacity = 0.9
                    },
                    new TextBlock
                    {
                        Text = "若要合并所有版本 (自动同步合并)，选择“所有版本(R)”或将此处留空。",
                        Opacity = 0.9
                    }
                }
            });

        var showWcLogBtn = UiKit.MakeButton("显示日志(O)", (_, _) => new LogWindow(_targetWcPath).Show(this));
        showWcLogBtn.MinWidth = 96;

        var wcGroup = UiKit.MakeGroupBox(
            "工作副本",
            new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                        Children =
                        {
                            new TextBlock
                            {
                                Text = _targetWcPath.Replace('\\', '/'),
                                VerticalAlignment = VerticalAlignment.Center,
                                TextTrimming = TextTrimming.CharacterEllipsis,
                                Margin = new Thickness(0, 0, 10, 0)
                            },
                            new Border { Child = showWcLogBtn, [Grid.ColumnProperty] = 1 }
                        }
                    },
                    _wcDirtyWarning1
                }
            });

        return new StackPanel
        {
            Spacing = 10,
            Children = { urlGroup, rangeGroup, wcGroup }
        };
    }

    private Control BuildStep1TwoTreesPage()
    {
        var browseFromBtn = UiKit.MakeButton("...", async (_, _) =>
        {
            var picked = await BrowseRepositoryUrlAsync(_treeFromUrlBox.Text);
            if (!string.IsNullOrEmpty(picked))
                _treeFromUrlBox.Text = picked;
        });
        browseFromBtn.MinWidth = 34;
        browseFromBtn.Padding = new Thickness(6, 2);

        var pickFromLogBtn = UiKit.MakeButton("显示日志(L)", async (_, _) =>
        {
            var rev = await OpenSingleRevLogPickerAsync(_treeFromUrlBox.Text, _treeFromRevBox.Text);
            if (!string.IsNullOrEmpty(rev))
            {
                _treeFromRevRadio.IsChecked = true;
                _treeFromRevBox.Text = rev;
            }
        });
        pickFromLogBtn.MinWidth = 96;

        var fromGroup = UiKit.MakeGroupBox(
            "起始：（合并范围的起始URL和版本）(F)",
            new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                        Children =
                        {
                            _treeFromUrlBox,
                            new Border { Margin = new Thickness(6, 0, 0, 0), Child = browseFromBtn, [Grid.ColumnProperty] = 1 }
                        }
                    },
                    _treeFromHeadRadio,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 10,
                        Children =
                        {
                            new Border { Width = 110, Child = _treeFromRevRadio },
                            _treeFromRevBox,
                            pickFromLogBtn
                        }
                    }
                }
            });

        var browseToBtn = UiKit.MakeButton("...", async (_, _) =>
        {
            var picked = await BrowseRepositoryUrlAsync(_treeToUrlBox.Text);
            if (!string.IsNullOrEmpty(picked))
                _treeToUrlBox.Text = picked;
        });
        browseToBtn.MinWidth = 34;
        browseToBtn.Padding = new Thickness(6, 2);

        var pickToLogBtn = UiKit.MakeButton("显示日志(O)", async (_, _) =>
        {
            var rev = await OpenSingleRevLogPickerAsync(_treeToUrlBox.Text, _treeToRevBox.Text);
            if (!string.IsNullOrEmpty(rev))
            {
                _treeToRevRadio.IsChecked = true;
                _treeToRevBox.Text = rev;
            }
        });
        pickToLogBtn.MinWidth = 96;

        var toGroup = UiKit.MakeGroupBox(
            "结束：（合并范围的结束URL和版本）(T)",
            new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                        Children =
                        {
                            _treeToUrlBox,
                            new Border { Margin = new Thickness(6, 0, 0, 0), Child = browseToBtn, [Grid.ColumnProperty] = 1 }
                        }
                    },
                    _treeToHeadRadio,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 10,
                        Children =
                        {
                            new Border { Width = 110, Child = _treeToRevRadio },
                            _treeToRevBox,
                            pickToLogBtn
                        }
                    }
                }
            });

        var showWcLogBtn = UiKit.MakeButton("显示日志(G)", (_, _) => new LogWindow(_targetWcPath).Show(this));
        showWcLogBtn.MinWidth = 96;

        var wcGroup = UiKit.MakeGroupBox(
            "工作副本",
            new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                        Children =
                        {
                            new TextBlock
                            {
                                Text = _targetWcPath.Replace('\\', '/'),
                                VerticalAlignment = VerticalAlignment.Center,
                                TextTrimming = TextTrimming.CharacterEllipsis,
                                Margin = new Thickness(0, 0, 10, 0)
                            },
                            new Border { Child = showWcLogBtn, [Grid.ColumnProperty] = 1 }
                        }
                    },
                    _wcDirtyWarning2
                }
            });

        return new StackPanel
        {
            Spacing = 10,
            Children = { fromGroup, toGroup, wcGroup }
        };
    }

    private Control BuildStep2OptionsPage()
    {
        var summaryGroup = UiKit.MakeGroupBox(
            "即将执行的合并摘要",
            _mergeSummaryText);

        var optionsGroup = UiKit.MakeGroupBox(
            "合并选项",
            new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 10,
                        Children =
                        {
                            new TextBlock { Text = "合并深度(D):", VerticalAlignment = VerticalAlignment.Center, Width = 85 },
                            _depthCombo
                        }
                    },
                    _ignoreAncestryCheck,
                    _recordOnlyCheck,
                    UiKit.MakeBanner("提示：可先点击左下角「测试合并(T)」进行干跑预演（--dry-run，不会改动任何本地文件），确认无异常冲突后再点击「合并(M)」。")
                }
            });

        return new StackPanel
        {
            Spacing = 12,
            Children = { summaryGroup, optionsGroup }
        };
    }

    private static Border BuildDirtyWcWarningBanner()
    {
        var banner = UiKit.MakeBanner("⚠️ 警告：有尚未保存/提交的本地修改！建议先提交或搁置本地改动再执行合并。", BannerTone.Warning);
        banner.IsVisible = false;
        return banner;
    }

    private async Task PreFillDefaultsAndCheckDirtyAsync()
    {
        try
        {
            var infoTask = AppRuntime.Instance.Svn.GetInfoAsync(_targetWcPath);
            var statusTask = AppRuntime.Instance.Svn.GetStatusAsync(_targetWcPath, includeUnversioned: false);
            await Task.WhenAll(infoTask, statusTask);

            var info = infoTask.Result;
            if (info is not null)
            {
                _repoRootUrl = info.RepositoryRoot;
                var suggestedSource = SuggestCounterpartBranchUrl(info, AppRuntime.Instance.Config.Current.RecentRepositoryUrls);

                if (string.IsNullOrEmpty(_rangeSourceUrlBox.Text) && !string.IsNullOrEmpty(suggestedSource))
                    _rangeSourceUrlBox.Text = suggestedSource;
                if (string.IsNullOrEmpty(_treeFromUrlBox.Text))
                    _treeFromUrlBox.Text = info.Url;
                if (string.IsNullOrEmpty(_treeToUrlBox.Text))
                    _treeToUrlBox.Text = !string.IsNullOrEmpty(suggestedSource) ? suggestedSource : info.Url;
            }

            bool hasDirty = statusTask.Result.Any(s =>
                s.ItemStatus is SvnItemStatus.Modified or SvnItemStatus.Added or SvnItemStatus.Deleted or SvnItemStatus.Replaced or SvnItemStatus.Conflicted ||
                s.PropsStatus is SvnItemStatus.Modified or SvnItemStatus.Conflicted);
            _wcDirtyWarning1.IsVisible = hasDirty;
            _wcDirtyWarning2.IsVisible = hasDirty;
        }
        catch
        {
            // Ignore prefill errors on invalid/offline paths
        }
    }

    private void GoBackStep()
    {
        if (_wizardStep > 0)
        {
            _wizardStep--;
            UpdateWizardStepVisuals();
        }
    }

    private async Task GoNextOrExecuteAsync()
    {
        if (_wizardStep == 0)
        {
            _wizardStep = 1;
            UpdateWizardStepVisuals();
            return;
        }

        if (_wizardStep == 1)
        {
            if (!await ValidateStep1InputsAsync())
                return;

            PopulateStep2Summary();
            _wizardStep = 2;
            UpdateWizardStepVisuals();
            return;
        }

        await ExecuteMergeAsync(dryRun: false);
    }

    private async Task<bool> ValidateStep1InputsAsync()
    {
        if (_radioRangeMode.IsChecked == true)
        {
            var srcUrl = _rangeSourceUrlBox.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(srcUrl))
            {
                await UiKit.ShowInfoAsync(this, "参数不完整", "请输入或选择「合并的源 URL(F)」。");
                return false;
            }
            return true;
        }
        else
        {
            var fromUrl = _treeFromUrlBox.Text?.Trim() ?? string.Empty;
            var toUrl = _treeToUrlBox.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(fromUrl) || string.IsNullOrEmpty(toUrl))
            {
                await UiKit.ShowInfoAsync(this, "参数不完整", "请填写「起始 URL」和「结束 URL」。");
                return false;
            }
            if (_treeFromRevRadio.IsChecked == true && string.IsNullOrWhiteSpace(_treeFromRevBox.Text))
            {
                await UiKit.ShowInfoAsync(this, "参数不完整", "请输入或通过「显示日志」选择起始版本号。");
                return false;
            }
            if (_treeToRevRadio.IsChecked == true && string.IsNullOrWhiteSpace(_treeToRevBox.Text))
            {
                await UiKit.ShowInfoAsync(this, "参数不完整", "请输入或通过「显示日志」选择结束版本号。");
                return false;
            }
            return true;
        }
    }

    private void PopulateStep2Summary()
    {
        if (_radioRangeMode.IsChecked == true)
        {
            var src = _rangeSourceUrlBox.Text?.Trim() ?? string.Empty;
            var spec = _radioAllRevs.IsChecked == true ? string.Empty : (_rangeSpecBox.Text?.Trim() ?? string.Empty);
            var scopeDesc = string.IsNullOrEmpty(spec)
                ? "所有尚未合入的版本 (自动同步合并)"
                : $"指定版本范围: {spec}";
            _mergeSummaryText.Text =
                $"合并模式: 合并一个版本范围\n合并源 URL: {src}\n合并范围: {scopeDesc}\n目标工作副本: {_targetWcPath}";
        }
        else
        {
            var fromUrl = _treeFromUrlBox.Text?.Trim() ?? string.Empty;
            var fromRev = _treeFromHeadRadio.IsChecked == true ? "HEAD" : (_treeFromRevBox.Text?.Trim() ?? "HEAD");
            var toUrl = _treeToUrlBox.Text?.Trim() ?? string.Empty;
            var toRev = _treeToHeadRadio.IsChecked == true ? "HEAD" : (_treeToRevBox.Text?.Trim() ?? "HEAD");
            _mergeSummaryText.Text =
                $"合并模式: 合并两个不同的树\n起始 (From): {fromUrl} @ {fromRev}\n结束 (To):   {toUrl} @ {toRev}\n目标工作副本: {_targetWcPath}";
        }
    }

    private void UpdateWizardStepVisuals()
    {
        _backBtn.IsEnabled = _wizardStep > 0;
        _dryRunBtn.IsVisible = _wizardStep == 2;
        _nextOrMergeBtn.Content = _wizardStep == 2 ? "合并(M)" : "下一步(N) >";

        if (_wizardStep == 0)
        {
            _headerTitleText.Text = "合并类型";
            _headerSubtitleText.Text = "选择合并类型";
            _stepContentHost.Child = _step0Page;
        }
        else if (_wizardStep == 1)
        {
            if (_radioRangeMode.IsChecked == true)
            {
                _headerTitleText.Text = "合并版本范围";
                _headerSubtitleText.Text = "选择合并的版本";
                _stepContentHost.Child = _step1RangePage;
            }
            else
            {
                _headerTitleText.Text = "合并树";
                _headerSubtitleText.Text = "为树合并选择 URL";
                _stepContentHost.Child = _step1TwoTreesPage;
            }
        }
        else
        {
            _headerTitleText.Text = "合并选项";
            _headerSubtitleText.Text = "确认合并参数并执行测试合并或正式合并";
            _stepContentHost.Child = _step2OptionsPage;
        }
    }

    private async Task OpenRangeLogPickerAsync()
    {
        var srcUrl = _rangeSourceUrlBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(srcUrl))
        {
            await UiKit.ShowInfoAsync(this, "请先填写源 URL", "请先输入或选择「合并的源 URL(F)」，再点击显示日志。");
            return;
        }

        var picker = new MergeLogPickerWindow(
            sourceUrl: srcUrl,
            targetWorkingCopyPath: _targetWcPath,
            initialRevisionSpec: _rangeSpecBox.Text,
            singleRevisionMode: false);

        var pickedRange = await picker.ShowDialog<string?>(this);
        if (pickedRange is not null)
        {
            _radioSpecificRange.IsChecked = true;
            _rangeSpecBox.Text = pickedRange;
        }
    }

    private async Task<string?> OpenSingleRevLogPickerAsync(string? rawUrl, string? currentRev)
    {
        var url = rawUrl?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(url))
        {
            await UiKit.ShowInfoAsync(this, "请先填写 URL", "请先输入或选择分支 URL，再点击显示日志。");
            return null;
        }

        var picker = new MergeLogPickerWindow(
            sourceUrl: url,
            targetWorkingCopyPath: null,
            initialRevisionSpec: currentRev,
            singleRevisionMode: true);

        return await picker.ShowDialog<string?>(this);
    }

    private async Task<string?> BrowseRepositoryUrlAsync(string? currentUrl)
    {
        var seed = !string.IsNullOrWhiteSpace(currentUrl)
            ? currentUrl.Trim()
            : (!string.IsNullOrEmpty(_repoRootUrl) ? _repoRootUrl : _targetWcPath);

        var picker = new RepoUrlPickerWindow(seed);
        return await picker.ShowDialog<string?>(this);
    }

    private static string SuggestCounterpartBranchUrl(SvnInfo wcInfo, IReadOnlyList<string> recentUrls)
    {
        var root = wcInfo.RepositoryRoot.TrimEnd('/');
        var wcUrl = wcInfo.Url.TrimEnd('/');

        // Prefer a recently used branch/trunk URL from the same repository (different from current WC URL)
        var recentSameRepo = recentUrls.FirstOrDefault(u =>
            !string.IsNullOrWhiteSpace(u) &&
            u.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(u.TrimEnd('/'), wcUrl, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(u.TrimEnd('/'), root, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(recentSameRepo))
            return recentSameRepo.TrimEnd('/');

        // If WC is on /branches/<name>[/subpath], suggest /trunk[/subpath]
        var branchesMarker = "/branches/";
        int brIdx = wcUrl.IndexOf(branchesMarker, StringComparison.OrdinalIgnoreCase);
        if (brIdx >= 0)
        {
            var afterBranches = wcUrl[(brIdx + branchesMarker.Length)..];
            int nextSlash = afterBranches.IndexOf('/');
            var subPath = nextSlash >= 0 ? afterBranches[nextSlash..] : string.Empty;
            return $"{root}/trunk{subPath}";
        }

        return $"{root}/branches";
    }

    private SvnDepth? GetSelectedDepth() => _depthCombo.SelectedIndex switch
    {
        1 => SvnDepth.Infinity,
        2 => SvnDepth.Immediates,
        3 => SvnDepth.Files,
        4 => SvnDepth.Empty,
        _ => null
    };

    private async Task ExecuteMergeAsync(bool dryRun)
    {
        if (!await ValidateStep1InputsAsync())
            return;

        bool recordOnly = _recordOnlyCheck.IsChecked == true;
        bool ignoreAncestry = _ignoreAncestryCheck.IsChecked == true;
        SvnDepth? depth = GetSelectedDepth();
        string modePrefix = dryRun ? "🧪 [测试合并 Dry-run] " : "";

        ProgressWindow progWin;
        if (_radioRangeMode.IsChecked == true)
        {
            var srcUrl = _rangeSourceUrlBox.Text!.Trim();
            var spec = _radioAllRevs.IsChecked == true ? string.Empty : (_rangeSpecBox.Text?.Trim() ?? string.Empty);

            AppRuntime.Instance.Config.AddRecentRepositoryUrl(srcUrl);
            var title = string.IsNullOrEmpty(spec)
                ? $"{modePrefix}自动合并所有未合入版本 ({srcUrl})"
                : $"{modePrefix}合并版本范围 ({spec})";

            progWin = new ProgressWindow(
                title,
                _targetWcPath,
                (prog, ct) => AppRuntime.Instance.Svn.MergeRevisionSpecAsync(
                    srcUrl, _targetWcPath, spec, dryRun, recordOnly, depth, ignoreAncestry, prog, ct),
                autoPromptConflicts: !dryRun);
        }
        else
        {
            var fUrl = _treeFromUrlBox.Text!.Trim();
            var fRev = _treeFromHeadRadio.IsChecked == true ? "HEAD" : (_treeFromRevBox.Text?.Trim() ?? "HEAD");
            var tUrl = _treeToUrlBox.Text!.Trim();
            var tRev = _treeToHeadRadio.IsChecked == true ? "HEAD" : (_treeToRevBox.Text?.Trim() ?? "HEAD");

            AppRuntime.Instance.Config.AddRecentRepositoryUrl(fUrl);
            AppRuntime.Instance.Config.AddRecentRepositoryUrl(tUrl);

            progWin = new ProgressWindow(
                $"{modePrefix}合并两个不同的树 ({fRev} -> {tRev})",
                _targetWcPath,
                (prog, ct) => AppRuntime.Instance.Svn.MergeTwoTreesAsync(
                    fUrl, fRev, tUrl, tRev, _targetWcPath, dryRun, recordOnly, prog, ct, depth, ignoreAncestry),
                autoPromptConflicts: !dryRun);
        }

        if (dryRun)
            progWin.Show(this);
        else
            UiKit.ShowStandaloneAndClose(progWin, this);
    }
}
