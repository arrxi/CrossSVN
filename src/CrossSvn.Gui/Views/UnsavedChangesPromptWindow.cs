using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

public enum UnsavedChangesDecision
{
    Cancel = 0,
    Save = 1,
    DiscardAndExit = 2
}

/// <summary>
/// TortoiseMerge-style Unsaved Modifications TaskDialog (`保存修改。` / `有尚未保存的修改！是否要保存你做的修改？`):
/// Displays a yellow warning shield/triangle icon and three command-link choices:
/// 1) 保存 (Save modifications to target file/property and close)
/// 2) 退出 (Discard modifications and exit Diff/Merge viewer)
/// 3) 取消 (Stay in Diff/Merge viewer)
/// </summary>
public sealed class UnsavedChangesPromptWindow : Window
{
    public UnsavedChangesPromptWindow(string? targetPath, string? propertyName = null)
    {
        Title = "CrossSVN - 差异对比器";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        MinWidth = 420;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var targetDisplay = string.IsNullOrWhiteSpace(targetPath) ? "当前本地工作副本" : targetPath;
        if (!string.IsNullOrWhiteSpace(propertyName))
            targetDisplay = $"{targetDisplay} ({propertyName})";

        var warningIcon = BuildWarningTriangleIcon();
        warningIcon.VerticalAlignment = VerticalAlignment.Top;
        warningIcon.Margin = new Thickness(0, 2, 14, 0);

        var headingTb = new TextBlock
        {
            Text = "保存修改。",
            FontSize = 16.5,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        headingTb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("AccentRevBrush");

        var messageTb = new TextBlock
        {
            Text = "有尚未保存的修改！\n是否要保存你做的修改？",
            FontSize = 12.5,
            Margin = new Thickness(0, 10, 0, 14),
            TextWrapping = TextWrapping.Wrap
        };
        messageTb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("PrimaryTextBrush");

        var saveCmdBtn = MakeCommandLinkButton(
            title: "保存",
            subtitle: $"修改已保存至{targetDisplay}",
            isPrimaryDefault: true,
            onClick: () => Close(UnsavedChangesDecision.Save));

        var discardCmdBtn = MakeCommandLinkButton(
            title: "退出",
            subtitle: "不保存修改并退出差异对比器",
            isPrimaryDefault: false,
            onClick: () => Close(UnsavedChangesDecision.DiscardAndExit));

        var stayCmdBtn = MakeCommandLinkButton(
            title: "取消",
            subtitle: "不要退出差异对比器",
            isPrimaryDefault: false,
            onClick: () => Close(UnsavedChangesDecision.Cancel));

        var rightColumn = new StackPanel
        {
            Children =
            {
                headingTb,
                messageTb,
                new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        saveCmdBtn,
                        discardCmdBtn,
                        stayCmdBtn
                    }
                }
            }
        };
        Grid.SetColumn(rightColumn, 1);

        var bodyGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            Children = { warningIcon, rightColumn }
        };

        var mainSurface = new Border
        {
            Padding = new Thickness(18, 16, 18, 16),
            Child = bodyGrid
        };
        mainSurface[!Border.BackgroundProperty] = new DynamicResourceExtension("InputBgBrush");

        var cancelFooterBtn = UiKit.MakeButton("取消", (_, _) => Close(UnsavedChangesDecision.Cancel));
        cancelFooterBtn.MinWidth = 76;
        cancelFooterBtn.IsCancel = true;

        var footerBar = new Border
        {
            Padding = new Thickness(14, 10),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Children = { cancelFooterBtn }
            }
        };
        footerBar[!Border.BackgroundProperty] = new DynamicResourceExtension("DialogBgBrush");
        footerBar[!Border.BorderBrushProperty] = new DynamicResourceExtension("CardBorderBrush");
        DockPanel.SetDock(footerBar, Dock.Bottom);

        Content = new DockPanel
        {
            Children =
            {
                footerBar,
                mainSurface
            }
        };
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape)
        {
            Close(UnsavedChangesDecision.Cancel);
            e.Handled = true;
        }
    }

    private static Control BuildWarningTriangleIcon()
    {
        var triangle = new Polygon
        {
            Points =
            [
                new Point(18, 2),
                new Point(34, 31),
                new Point(2, 31)
            ],
            Fill = SolidColorBrush.Parse("#FACC15"),
            Stroke = SolidColorBrush.Parse("#CA8A04"),
            StrokeThickness = 1.5,
            StrokeJoin = PenLineJoin.Round
        };

        var bang = new TextBlock
        {
            Text = "!",
            FontSize = 20,
            FontWeight = FontWeight.Bold,
            Foreground = SolidColorBrush.Parse("#111827"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 5, 0, 0)
        };

        return new Grid
        {
            Width = 36,
            Height = 34,
            Children = { triangle, bang }
        };
    }

    private static Button MakeCommandLinkButton(
        string title,
        string subtitle,
        bool isPrimaryDefault,
        Action onClick)
    {
        var arrowTb = new TextBlock
        {
            Text = "➔",
            FontSize = 15,
            FontWeight = FontWeight.Bold,
            Margin = new Thickness(0, 1, 10, 0),
            VerticalAlignment = VerticalAlignment.Top
        };
        arrowTb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("AccentRevBrush");

        var titleTb = new TextBlock
        {
            Text = title,
            FontSize = 14.5,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        titleTb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("AccentRevBrush");

        var subTb = new TextBlock
        {
            Text = subtitle,
            FontSize = 12,
            Margin = new Thickness(0, 3, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        subTb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("AccentRevBrush");

        var textCol = new StackPanel { Children = { titleTb, subTb } };
        Grid.SetColumn(textCol, 1);

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            Children = { arrowTb, textCol }
        };

        var btn = new Button
        {
            Content = grid,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(12, 9),
            CornerRadius = new CornerRadius(2),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            IsDefault = isPrimaryDefault
        };

        if (isPrimaryDefault)
            btn[!Button.BorderBrushProperty] = new DynamicResourceExtension("WinPrimaryBorderBrush");
        else
            btn.BorderBrush = Brushes.Transparent;

        btn.Click += (_, _) => onClick();
        return btn;
    }
}
