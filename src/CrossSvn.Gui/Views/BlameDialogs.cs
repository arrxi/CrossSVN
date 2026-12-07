using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CrossSvn.Core.Models;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// TortoiseSVN-style Blame range &amp; diff options dialog shown before running SVN Blame.
/// </summary>
public sealed class BlameOptionsWindow : Window
{
    private readonly string _pathOrUrl;
    private readonly TextBox _fromRevBox;
    private readonly RadioButton _headRadio;
    private readonly RadioButton _specificRevRadio;
    private readonly TextBox _toRevBox;
    private readonly CheckBox _ignoreCrlfCheck;
    private readonly RadioButton _compareWsRadio;
    private readonly RadioButton _ignoreWsChangeRadio;
    private readonly RadioButton _ignoreAllWsRadio;
    private readonly CheckBox _useTextEditorCheck;
    private readonly CheckBox _includeMergeCheck;
    private readonly Button _okBtn;
    private readonly TextBlock _errorText;
    private bool _isBusy;

    /// <summary>
    /// Optional callback when used as a re-configure dialog from an existing BlameWindow.
    /// If null, clicking OK launches BlameProgressWindow + BlameWindow (or text editor) directly.
    /// </summary>
    public BlameOptions? ResultOptions { get; private set; }
    private readonly bool _returnOptionsOnly;

    public BlameOptionsWindow(
        string pathOrUrl,
        string? initialEndRevision = null,
        string initialStartRevision = "1",
        bool returnOptionsOnly = false)
    {
        _pathOrUrl = pathOrUrl;
        _returnOptionsOnly = returnOptionsOnly;

        var displayPath = pathOrUrl.Length > 72
            ? pathOrUrl[..28] + "..." + pathOrUrl[^40..]
            : pathOrUrl;
        Title = GuiLocalizer.Format("blame.options.title", displayPath);
        Width = 560;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _fromRevBox = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(initialStartRevision) ? "1" : initialStartRevision.Trim(),
            Watermark = "1"
        };

        bool hasExplicitNumEnd = !string.IsNullOrWhiteSpace(initialEndRevision) &&
                                 long.TryParse(initialEndRevision.Trim(), out _);

        _headRadio = new RadioButton
        {
            Content = GuiLocalizer.L("blame.options.head_rev"),
            GroupName = "BlameEndRev",
            IsChecked = !hasExplicitNumEnd
        };
        _specificRevRadio = new RadioButton
        {
            Content = GuiLocalizer.L("blame.options.specific_rev"),
            GroupName = "BlameEndRev",
            IsChecked = hasExplicitNumEnd,
            VerticalAlignment = VerticalAlignment.Center
        };
        _toRevBox = new TextBox
        {
            Text = hasExplicitNumEnd ? initialEndRevision!.Trim() : string.Empty,
            Width = 140,
            IsEnabled = hasExplicitNumEnd,
            Watermark = GuiLocalizer.L("blame.options.rev_watermark")
        };

        _headRadio.IsCheckedChanged += (_, _) =>
        {
            if (_headRadio.IsChecked == true)
                _toRevBox.IsEnabled = false;
        };
        _specificRevRadio.IsCheckedChanged += (_, _) =>
        {
            if (_specificRevRadio.IsChecked == true)
            {
                _toRevBox.IsEnabled = true;
                _toRevBox.Focus();
            }
        };

        _ignoreCrlfCheck = new CheckBox
        {
            Content = GuiLocalizer.L("blame.options.ignore_crlf"),
            IsChecked = true
        };
        _compareWsRadio = new RadioButton
        {
            Content = GuiLocalizer.L("blame.options.compare_ws"),
            GroupName = "BlameWsMode",
            IsChecked = true
        };
        _ignoreWsChangeRadio = new RadioButton
        {
            Content = GuiLocalizer.L("blame.options.ignore_ws_change"),
            GroupName = "BlameWsMode"
        };
        _ignoreAllWsRadio = new RadioButton
        {
            Content = GuiLocalizer.L("blame.options.ignore_all_ws"),
            GroupName = "BlameWsMode"
        };

        _useTextEditorCheck = new CheckBox
        {
            Content = GuiLocalizer.L("blame.options.use_text_editor"),
            IsChecked = false
        };
        _includeMergeCheck = new CheckBox
        {
            Content = GuiLocalizer.L("blame.options.include_merge"),
            IsChecked = false
        };

        _errorText = new TextBlock
        {
            Foreground = UiKit.ThemeBrush("DangerTextBrush", "#DC2626"),
            FontSize = 11.5,
            IsVisible = false,
            TextWrapping = TextWrapping.Wrap
        };

        _okBtn = UiKit.MakePrimaryButton(GuiLocalizer.L("common.ok"), async (_, _) => await OnConfirmAsync());
        _okBtn.Width = 88;
        _okBtn.IsDefault = true;

        var cancelBtn = UiKit.MakeButton(GuiLocalizer.L("common.cancel"), (_, _) => Close(null));
        cancelBtn.Width = 88;
        cancelBtn.IsCancel = true;

        var fromGroup = MakeGroupBox(GuiLocalizer.L("blame.options.from_rev"), new StackPanel
        {
            Margin = new Thickness(0, 6, 0, 2),
            Children = { _fromRevBox }
        });

        var toRevRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,10,*")
        };
        Grid.SetColumn(_specificRevRadio, 0);
        toRevRow.Children.Add(_specificRevRadio);
        Grid.SetColumn(_toRevBox, 2);
        toRevRow.Children.Add(_toRevBox);

        var toGroup = MakeGroupBox(GuiLocalizer.L("blame.options.to_rev"), new StackPanel
        {
            Spacing = 6,
            Children = { _headRadio, toRevRow }
        });

        var topRevGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,12,1.25*")
        };
        Grid.SetColumn(fromGroup, 0);
        topRevGrid.Children.Add(fromGroup);
        Grid.SetColumn(toGroup, 2);
        topRevGrid.Children.Add(toGroup);

        var diffGroup = MakeGroupBox(GuiLocalizer.L("blame.options.diff_options"), new StackPanel
        {
            Spacing = 4,
            Children =
            {
                _ignoreCrlfCheck,
                new StackPanel
                {
                    Spacing = 2,
                    Margin = new Thickness(0, 4, 0, 0),
                    Children = { _compareWsRadio, _ignoreWsChangeRadio, _ignoreAllWsRadio }
                }
            }
        });

        var bottomGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 8, 0, 0)
        };
        var extraChecks = new StackPanel
        {
            Spacing = 4,
            Children = { _useTextEditorCheck, _includeMergeCheck }
        };
        Grid.SetColumn(extraChecks, 0);
        bottomGrid.Children.Add(extraChecks);

        var btnPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Bottom,
            Children = { _okBtn, cancelBtn }
        };
        Grid.SetColumn(btnPanel, 1);
        bottomGrid.Children.Add(btnPanel);

        Content = new DockPanel
        {
            Margin = new Thickness(16),
            Children =
            {
                new Border
                {
                    Margin = new Thickness(0, 10, 0, 0),
                    Child = bottomGrid,
                    [DockPanel.DockProperty] = Dock.Bottom
                },
                new StackPanel
                {
                    Spacing = 10,
                    Children =
                    {
                        topRevGrid,
                        diffGroup,
                        _errorText
                    }
                }
            }
        };

        Opened += async (_, _) =>
        {
            _fromRevBox.Focus();
            _fromRevBox.SelectAll();

            if (!hasExplicitNumEnd)
                await AutoFillCurrentRevisionAsync();
        };
    }

    private static Border MakeGroupBox(string title, Control body)
    {
        return new Border
        {
            BorderBrush = UiKit.ThemeBrush("CardBorderBrush", "#CBD5E1"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 8),
            Child = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock
                    {
                        Text = title,
                        FontSize = 12,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = UiKit.ThemeBrush("PrimaryTextBrush", "#0F172A")
                    },
                    body
                }
            }
        };
    }

    private async Task AutoFillCurrentRevisionAsync()
    {
        try
        {
            var info = await AppRuntime.Instance.Svn.GetInfoAsync(_pathOrUrl);
            if (info is not null && info.Revision > 0)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (string.IsNullOrWhiteSpace(_toRevBox.Text))
                    {
                        _toRevBox.Text = info.Revision.ToString();
                        _specificRevRadio.IsChecked = true;
                        _toRevBox.IsEnabled = true;
                    }
                });
            }
        }
        catch
        {
            // Keep HEAD selected if svn info is unavailable
        }
    }

    private async Task OnConfirmAsync()
    {
        if (_isBusy) return;
        _errorText.IsVisible = false;

        var startRev = string.IsNullOrWhiteSpace(_fromRevBox.Text) ? "1" : _fromRevBox.Text.Trim();
        var endRev = _headRadio.IsChecked == true
            ? "HEAD"
            : (_toRevBox.Text ?? string.Empty).Trim();

        if (_specificRevRadio.IsChecked == true && string.IsNullOrWhiteSpace(endRev))
        {
            _errorText.Text = GuiLocalizer.L("blame.options.err_empty_end_rev");
            _errorText.IsVisible = true;
            _toRevBox.Focus();
            return;
        }

        if (long.TryParse(startRev, out long sNum) && long.TryParse(endRev, out long eNum) && sNum > eNum)
        {
            _errorText.Text = GuiLocalizer.Format("blame.options.err_invalid_range", sNum, eNum);
            _errorText.IsVisible = true;
            _fromRevBox.Focus();
            return;
        }

        var wsMode = _ignoreAllWsRadio.IsChecked == true
            ? BlameWhitespaceMode.IgnoreAllSpace
            : _ignoreWsChangeRadio.IsChecked == true
                ? BlameWhitespaceMode.IgnoreSpaceChange
                : BlameWhitespaceMode.Compare;

        var options = new BlameOptions(
            StartRevision: startRev,
            EndRevision: endRev,
            IgnoreEolStyle: _ignoreCrlfCheck.IsChecked == true,
            WhitespaceMode: wsMode,
            IncludeMergeHistory: _includeMergeCheck.IsChecked == true,
            OpenInTextEditor: _useTextEditorCheck.IsChecked == true);

        if (_returnOptionsOnly)
        {
            ResultOptions = options;
            Close(options);
            return;
        }

        _isBusy = true;
        _okBtn.IsEnabled = false;
        try
        {
            var (cancelled, entries, error) = await BlameProgressWindow.RunBlameWithProgressAsync(this, _pathOrUrl, options);
            if (cancelled)
                return;

            if (!string.IsNullOrEmpty(error))
            {
                _errorText.Text = error;
                _errorText.IsVisible = true;
                return;
            }

            if (options.OpenInTextEditor)
            {
                OpenBlameInExternalTextEditor(_pathOrUrl, options, entries);
                Close(options);
                return;
            }

            var blameWin = new BlameWindow(_pathOrUrl, options, entries);
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
                desktop.MainWindow == this)
            {
                desktop.MainWindow = blameWin;
            }
            blameWin.Show();
            Close(options);
        }
        finally
        {
            _isBusy = false;
            _okBtn.IsEnabled = true;
        }
    }

    public static void OpenBlameInExternalTextEditor(
        string pathOrUrl,
        BlameOptions options,
        IReadOnlyList<BlameLineEntry> entries)
    {
        var safeName = Path.GetFileName(pathOrUrl);
        if (string.IsNullOrWhiteSpace(safeName)) safeName = "blame";
        var tmpFile = Path.Combine(
            Path.GetTempPath(),
            $"{safeName}.r{options.StartRevision}-{options.EndRevision}.blame.txt");

        var sb = new StringBuilder();
        foreach (var e in entries)
        {
            var rev = e.Revision.HasValue ? e.Revision.Value.ToString().PadLeft(8) : "       -";
            var author = (e.Author.Length > 16 ? e.Author[..16] : e.Author).PadRight(16);
            var dt = e.Date?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "                   ";
            sb.Append($"{e.LineNumber,6}  {rev}  {author}  {dt}  {e.Content}");
            sb.AppendLine();
        }

        File.WriteAllText(tmpFile, sb.ToString(), new UTF8Encoding(false));
        Process.Start(new ProcessStartInfo(tmpFile) { UseShellExecute = true });
    }
}

/// <summary>
/// System-style progress dialog shown while SVN Blame is running (with cancel support).
/// </summary>
public sealed class BlameProgressWindow : Window
{
    private readonly TextBlock _statusText;
    private readonly ProgressBar _progressBar;
    private readonly CancellationTokenSource _cts;
    private readonly Button _cancelBtn;

    private BlameProgressWindow(string pathOrUrl, BlameOptions options, CancellationTokenSource cts)
    {
        _cts = cts;

        Title = GuiLocalizer.L("blame.progress.title");
        Width = 440;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var banner = new Border
        {
            Height = 48,
            Padding = new Thickness(16, 0),
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.Parse("#DCE6F7"), 0.0),
                    new GradientStop(Color.Parse("#EEF3FB"), 0.55),
                    new GradientStop(Color.Parse("#C9D6EE"), 1.0)
                }
            },
            Child = new TextBlock
            {
                Text = GuiLocalizer.L("blame.progress.please_wait"),
                FontSize = 16,
                FontWeight = FontWeight.Medium,
                Foreground = SolidColorBrush.Parse("#0F172A"),
                VerticalAlignment = VerticalAlignment.Center
            }
        };

        _statusText = new TextBlock
        {
            Text = GuiLocalizer.Format("blame.progress.processing", options.StartRevision, options.EndRevision, Path.GetFileName(pathOrUrl)),
            FontSize = 12.5,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        _progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            IsIndeterminate = true,
            Height = 18,
            Foreground = SolidColorBrush.Parse("#16A34A")
        };

        _cancelBtn = UiKit.MakeButton(GuiLocalizer.L("common.cancel"), (_, _) =>
        {
            _cancelBtn!.IsEnabled = false;
            _statusText.Text = GuiLocalizer.L("blame.progress.cancelling");
            try { _cts.Cancel(); } catch { }
        });
        _cancelBtn.Width = 84;
        _cancelBtn.IsCancel = true;

        Closing += (_, _) =>
        {
            try
            {
                if (!_cts.IsCancellationRequested)
                    _cts.Cancel();
            }
            catch { }
        };

        Content = new DockPanel
        {
            Children =
            {
                new Border
                {
                    BorderBrush = UiKit.ThemeBrush("CardBorderBrush", "#E2E8F0"),
                    BorderThickness = new Thickness(0, 1, 0, 0),
                    Padding = new Thickness(16, 10),
                    Child = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Children = { _cancelBtn }
                    },
                    [DockPanel.DockProperty] = Dock.Bottom
                },
                new StackPanel
                {
                    Children =
                    {
                        banner,
                        new StackPanel
                        {
                            Margin = new Thickness(16, 14, 16, 12),
                            Spacing = 12,
                            Children = { _statusText, _progressBar }
                        }
                    }
                }
            }
        };
    }

    private void UpdateProgress(int percent, string status)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _statusText.Text = status;
            if (percent >= 70)
            {
                _progressBar.IsIndeterminate = false;
                _progressBar.Value = Math.Clamp(percent, 0, 100);
            }
        });
    }

    public static async Task<(bool Cancelled, IReadOnlyList<BlameLineEntry> Entries, string? Error)> RunBlameWithProgressAsync(
        Window owner,
        string pathOrUrl,
        BlameOptions options)
    {
        using var cts = new CancellationTokenSource();
        var progressWin = new BlameProgressWindow(pathOrUrl, options, cts);

        IReadOnlyList<BlameLineEntry> entries = [];
        string? error = null;
        bool cancelled = false;

        var progress = new Progress<(int Percent, string Status)>(p => progressWin.UpdateProgress(p.Percent, p.Status));

        var workTask = Task.Run(async () =>
        {
            try
            {
                entries = await AppRuntime.Instance.Svn.GetBlameAsync(pathOrUrl, options, progress, cts.Token);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            finally
            {
                Dispatcher.UIThread.Post(() =>
                {
                    try { progressWin.Close(); } catch { }
                });
            }
        });

        await progressWin.ShowDialog(owner);
        await workTask;

        if (cts.IsCancellationRequested && entries.Count == 0 && error is null)
            cancelled = true;

        return (cancelled, entries, error);
    }
}
