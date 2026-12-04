using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// Universal "Go To Line" (Ctrl+G) modal dialog for all file-content viewers
/// (BlameWindow, DiffMergeWindow, PatchViewer, TableDiffWindow, BinaryHexDiffWindow, etc.).
/// </summary>
public sealed class GoToLineDialog : Window
{
    private readonly TextBox _lineInput;
    private readonly TextBlock _errorText;
    private readonly int _maxLine;

    public int? SelectedLine { get; private set; }

    public GoToLineDialog(int currentLine, int maxLine, string? promptLabel = null, string? windowTitle = null)
    {
        _maxLine = Math.Max(1, maxLine);
        int initialLine = Math.Clamp(currentLine, 1, _maxLine);

        Title = windowTitle ?? "跳转行";
        Width = 350;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _lineInput = new TextBox
        {
            Text = initialLine.ToString(),
            Watermark = $"1 - {_maxLine}"
        };

        _errorText = new TextBlock
        {
            Foreground = UiKit.ThemeBrush("DangerTextBrush", "#DC2626"),
            FontSize = 11.5,
            IsVisible = false
        };

        var okBtn = UiKit.MakePrimaryButton("确定(O)", (_, _) => TryConfirm());
        okBtn.IsDefault = true;
        var cancelBtn = UiKit.MakeButton("取消", (_, _) => Close(null));
        cancelBtn.IsCancel = true;

        _lineInput.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                TryConfirm();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close(null);
            }
        };

        Content = new DockPanel
        {
            Margin = new Thickness(16),
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Margin = new Thickness(0, 12, 0, 0),
                    Children = { okBtn, cancelBtn },
                    [DockPanel.DockProperty] = Dock.Bottom
                },
                new StackPanel
                {
                    Spacing = 6,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = promptLabel ?? $"行号 (1 - {_maxLine}):",
                            FontWeight = FontWeight.Medium
                        },
                        _lineInput,
                        _errorText
                    }
                }
            }
        };

        Opened += (_, _) =>
        {
            _lineInput.Focus();
            _lineInput.SelectAll();
        };
    }

    private void TryConfirm()
    {
        var raw = (_lineInput.Text ?? string.Empty).Trim();
        if (!int.TryParse(raw, out int line) || line < 1 || line > _maxLine)
        {
            _errorText.Text = $"请输入 1 到 {_maxLine} 之间的有效行号。";
            _errorText.IsVisible = true;
            _lineInput.Focus();
            _lineInput.SelectAll();
            return;
        }

        SelectedLine = line;
        Close(line);
    }
}

/// <summary>
/// TortoiseBlame-style Find dialog (Ctrl+F) with Case-Sensitive toggle and Up/Down direction.
/// </summary>
public sealed class FindTextDialog : Window
{
    private readonly TextBox _queryInput;
    private readonly CheckBox _matchCaseCheck;
    private readonly RadioButton _dirUpRadio;
    private readonly RadioButton _dirDownRadio;
    private readonly Button _findNextBtn;
    private readonly TextBlock _statusText;
    private readonly Func<string, bool, bool, bool> _onFind;

    public string QueryText => _queryInput.Text ?? string.Empty;
    public bool MatchCase => _matchCaseCheck.IsChecked == true;
    public bool SearchUp => _dirUpRadio.IsChecked == true;

    public FindTextDialog(
        Func<string, bool, bool, bool> onFind,
        string? initialQuery = null,
        bool initialMatchCase = false,
        bool initialSearchUp = false)
    {
        _onFind = onFind;

        Title = "查找";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _queryInput = new TextBox
        {
            Text = initialQuery ?? string.Empty,
            Watermark = "输入要查找的文本..."
        };

        _matchCaseCheck = new CheckBox
        {
            Content = "区分大小写(C)",
            IsChecked = initialMatchCase,
            VerticalAlignment = VerticalAlignment.Center
        };

        _dirUpRadio = new RadioButton
        {
            Content = "向上(U)",
            GroupName = "FindDirection",
            IsChecked = initialSearchUp
        };
        _dirDownRadio = new RadioButton
        {
            Content = "向下(D)",
            GroupName = "FindDirection",
            IsChecked = !initialSearchUp
        };

        _statusText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = UiKit.ThemeBrush("DangerTextBrush", "#DC2626"),
            IsVisible = false,
            Margin = new Thickness(0, 6, 0, 0)
        };

        _findNextBtn = UiKit.MakePrimaryButton("查找下一个(F)", (_, _) => ExecuteFind());
        _findNextBtn.Width = 104;
        _findNextBtn.IsDefault = true;

        var cancelBtn = UiKit.MakeButton("取消", (_, _) => Close());
        cancelBtn.Width = 104;
        cancelBtn.IsCancel = true;

        void UpdateBtnState()
        {
            _findNextBtn.IsEnabled = !string.IsNullOrEmpty(_queryInput.Text);
        }

        _queryInput.TextChanged += (_, _) =>
        {
            _statusText.IsVisible = false;
            UpdateBtnState();
        };
        _queryInput.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                ExecuteFind();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        };
        UpdateBtnState();

        var dirGroup = new Border
        {
            BorderBrush = UiKit.ThemeBrush("CardBorderBrush", "#CBD5E1"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 6),
            Child = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock
                    {
                        Text = "方向",
                        FontSize = 11.5,
                        Foreground = UiKit.ThemeBrush("MutedTextBrush", "#64748B")
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 14,
                        Children = { _dirUpRadio, _dirDownRadio }
                    }
                }
            }
        };

        var mainGrid = new Grid
        {
            Margin = new Thickness(14),
            ColumnDefinitions = new ColumnDefinitions("*,12,Auto"),
            RowDefinitions = new RowDefinitions("Auto,12,Auto,Auto")
        };

        var inputRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,8,*")
        };
        var findLabel = new TextBlock
        {
            Text = "查找内容(N):",
            VerticalAlignment = VerticalAlignment.Center
        };
        inputRow.Children.Add(findLabel);
        Grid.SetColumn(_queryInput, 2);
        inputRow.Children.Add(_queryInput);

        Grid.SetRow(inputRow, 0);
        Grid.SetColumn(inputRow, 0);
        mainGrid.Children.Add(inputRow);

        var optionsRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto")
        };
        Grid.SetColumn(_matchCaseCheck, 0);
        optionsRow.Children.Add(_matchCaseCheck);
        Grid.SetColumn(dirGroup, 2);
        optionsRow.Children.Add(dirGroup);

        Grid.SetRow(optionsRow, 2);
        Grid.SetColumn(optionsRow, 0);
        mainGrid.Children.Add(optionsRow);

        Grid.SetRow(_statusText, 3);
        Grid.SetColumn(_statusText, 0);
        Grid.SetColumnSpan(_statusText, 3);
        mainGrid.Children.Add(_statusText);

        var rightBtns = new StackPanel
        {
            Spacing = 8,
            Children = { _findNextBtn, cancelBtn }
        };
        Grid.SetRow(rightBtns, 0);
        Grid.SetRowSpan(rightBtns, 3);
        Grid.SetColumn(rightBtns, 2);
        mainGrid.Children.Add(rightBtns);

        Content = mainGrid;

        Opened += (_, _) =>
        {
            _queryInput.Focus();
            _queryInput.SelectAll();
        };
    }

    private void ExecuteFind()
    {
        if (string.IsNullOrEmpty(_queryInput.Text)) return;
        bool found = _onFind(_queryInput.Text, _matchCaseCheck.IsChecked == true, _dirUpRadio.IsChecked == true);
        if (!found)
        {
            _statusText.Text = $"找不到 \"{_queryInput.Text}\"";
            _statusText.IsVisible = true;
        }
        else
        {
            _statusText.IsVisible = false;
        }
    }
}
