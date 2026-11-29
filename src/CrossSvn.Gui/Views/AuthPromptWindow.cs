using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CrossSvn.Core.Engine;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// TortoiseSVN-style interactive SVN Authentication dialog displayed automatically
/// when Checkout / Update / Commit / Repo-Browser / Choose Items encounters missing credentials
/// or insufficient permissions (401/403/E170001/E175013/E215004/E220001).
/// </summary>
public sealed class AuthPromptWindow : Window
{
    private readonly TextBox _userBox;
    private readonly TextBox _passBox;
    private readonly CheckBox _saveCheck;

    public SvnCredentialPromptResult? Result { get; private set; }

    public AuthPromptWindow(SvnCredentialRequest request)
    {
        Title = "身份认证 (Authentication) - CrossSVN";
        Width = 480;
        SizeToContent = SizeToContent.Height;
        MinWidth = 420;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        bool isPermissionDenied =
            request.ErrorDetail.Contains("E175013", StringComparison.OrdinalIgnoreCase) ||
            request.ErrorDetail.Contains("403", StringComparison.OrdinalIgnoreCase) ||
            request.ErrorDetail.Contains("forbidden", StringComparison.OrdinalIgnoreCase) ||
            request.ErrorDetail.Contains("Authorization failed", StringComparison.OrdinalIgnoreCase) ||
            request.ErrorDetail.Contains("Access denied", StringComparison.OrdinalIgnoreCase) ||
            request.ErrorDetail.Contains("E220001", StringComparison.OrdinalIgnoreCase) ||
            request.ErrorDetail.Contains("禁止访问", StringComparison.Ordinal) ||
            request.ErrorDetail.Contains("拒绝访问", StringComparison.Ordinal);

        string bannerMsg;
        BannerTone bannerTone;
        if (isPermissionDenied)
        {
            bannerMsg = request.AttemptNumber > 1
                ? $"当前账号仍无访问权限（第 {request.AttemptNumber} 次尝试），请更换有权限的 SVN 账号和密码："
                : "当前账号没有该仓库的访问权限，请输入有权限的 SVN 账号和密码：";
            bannerTone = BannerTone.Warning;
        }
        else if (request.AttemptNumber > 1)
        {
            bannerMsg = $"账号或密码认证失败（第 {request.AttemptNumber} 次尝试），请检查后重新输入：";
            bannerTone = BannerTone.Warning;
        }
        else
        {
            bannerMsg = "访问该 SVN 仓库需要身份认证，请输入您的 SVN 账号和密码：";
            bannerTone = BannerTone.Info;
        }

        var banner = UiKit.MakeBanner(bannerMsg, bannerTone);

        var targetDisplay = !string.IsNullOrWhiteSpace(request.Realm)
            ? request.Realm
            : request.TargetUrl;
        var targetText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(targetDisplay) ? "(SVN 仓库)" : targetDisplay,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5
        };

        _userBox = new TextBox
        {
            Text = request.SuggestedUsername ?? string.Empty,
            Watermark = "请输入 SVN 用户名",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        _passBox = new TextBox
        {
            PasswordChar = '●',
            Watermark = "请输入密码",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        _saveCheck = new CheckBox
        {
            Content = "保存认证信息 (Save authentication)",
            IsChecked = true,
            Margin = new Thickness(0, 4, 0, 0)
        };

        var formGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("96,*"),
            RowDefinitions = new RowDefinitions("Auto,Auto"),
            Children =
            {
                new TextBlock { Text = "用户名:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 8) },
                new Panel { Children = { _userBox }, Margin = new Thickness(0, 0, 0, 8), [Grid.ColumnProperty] = 1 },
                new TextBlock { Text = "密码:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), [Grid.RowProperty] = 1 },
                new Panel { Children = { _passBox }, [Grid.RowProperty] = 1, [Grid.ColumnProperty] = 1 }
            }
        };

        var detailSummary = ExtractBriefErrorLine(request.ErrorDetail);
        var errorDetailBlock = new TextBlock
        {
            Text = detailSummary,
            FontSize = 11,
            Opacity = 0.72,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = !string.IsNullOrWhiteSpace(detailSummary)
        };

        var okBtn = UiKit.MakePrimaryButton("确定(O)", (_, _) => Submit());
        okBtn.IsDefault = true;
        okBtn.MinWidth = 84;

        var cancelBtn = UiKit.MakeButton("取消", (_, _) => Close(null));
        cancelBtn.IsCancel = true;
        cancelBtn.MinWidth = 84;

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 8, 0, 0),
            Children = { okBtn, cancelBtn }
        };

        Content = new StackPanel
        {
            Margin = new Thickness(14),
            Spacing = 10,
            Children =
            {
                banner,
                new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock { Text = "认证域 / 仓库地址:", FontSize = 11.5, Opacity = 0.75 },
                        targetText
                    }
                },
                formGrid,
                _saveCheck,
                errorDetailBlock,
                buttons
            }
        };

        Opened += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_userBox.Text))
            {
                _userBox.Focus();
            }
            else
            {
                _passBox.Focus();
            }
        };
    }

    private void Submit()
    {
        var user = (_userBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(user))
        {
            _userBox.Focus();
            return;
        }

        Result = new SvnCredentialPromptResult(
            user,
            _passBox.Text ?? string.Empty,
            _saveCheck.IsChecked == true);
        Close(Result);
    }

    private static string ExtractBriefErrorLine(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var lines = raw
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .Take(2);
        var joined = string.Join(" | ", lines);
        return joined.Length > 240 ? joined[..240] + "..." : joined;
    }
}
