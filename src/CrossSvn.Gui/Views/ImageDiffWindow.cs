using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using CrossSvn.Gui.Services;

namespace CrossSvn.Gui.Views;

/// <summary>
/// Built-in Professional Image Diff Viewer (FR-07-02 P1,対标 TortoiseIDiff):
/// 1. Side-by-Side Synchronized Zoom & Pan
/// 2. Onion-Skin Alpha Blend Slider
/// 3. Swipe Curtain Wipe Split Slider
/// 4. Pixel-level RGB Absolute Difference Heatmap + Live Resolution & Size Delta Footer
/// Supports PNG, JPG, WebP, BMP, GIF, and native 24/32-bit TGA game textures.
/// </summary>
public sealed class ImageDiffWindow : Window
{
    private Bitmap? _leftBitmap;
    private Bitmap? _rightBitmap;
    private WriteableBitmap? _pixelDiffBitmap;
    private long _leftBytes;
    private long _rightBytes;
    private int _changedPixelCount;
    private double _changedPixelRatio;

    private readonly ComboBox _modeCombo;
    private readonly Slider _zoomSlider;
    private readonly Slider _blendOrSwipeSlider;
    private readonly TextBlock _sliderLabel;
    private readonly ContentControl _stageHost;
    private readonly TextBlock _statsFooter;
    private string _leftTitle = "Base";
    private string _rightTitle = "Working Copy";

    public static ImageDiffWindow CreateForTwoLocalFiles(string leftFilePath, string rightFilePath)
    {
        return new ImageDiffWindow(rightFilePath, leftRev: null, rightRev: null, explicitLeftFilePath: leftFilePath);
    }

    public ImageDiffWindow(string pathOrUrl, string? leftRev = null, string? rightRev = null, string? explicitLeftFilePath = null)
    {
        Title = $"CrossSVN - 专业图像差异对比器 (Image Diff) - {Path.GetFileName(pathOrUrl)}";
        Width = 1080;
        Height = 720;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _modeCombo = new ComboBox
        {
            ItemsSource = new[]
            {
                "1. 双图并排同步对比 (Side-by-Side)",
                "2. 洋葱皮透明度叠加 (Onion Skin Alpha)",
                "3. 卷帘擦除对比 (Swipe Wipe)",
                "4. 像素级 RGB 差异绝对值高亮 (Pixel Diff)"
            },
            SelectedIndex = 0,
            Width = 290
        };
        _modeCombo.SelectionChanged += (_, _) => RebuildStage();

        _zoomSlider = new Slider { Minimum = 0.25, Maximum = 4.0, Value = 1.0, Width = 140 };
        _zoomSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property == Avalonia.Controls.Primitives.RangeBase.ValueProperty)
                RebuildStage();
        };

        _sliderLabel = new TextBlock { Text = "叠加比例: 50%", VerticalAlignment = VerticalAlignment.Center, Width = 115 };
        _blendOrSwipeSlider = new Slider { Minimum = 0.0, Maximum = 1.0, Value = 0.5, Width = 180 };
        _blendOrSwipeSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property == Avalonia.Controls.Primitives.RangeBase.ValueProperty)
            {
                _sliderLabel.Text = $"{(_modeCombo.SelectedIndex == 2 ? "卷帘位置" : "洋葱皮透明度")}: {_blendOrSwipeSlider.Value * 100:F0}%";
                RebuildStage();
            }
        };

        _stageHost = new ContentControl();
        _statsFooter = new TextBlock { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };

        var toolbar = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 10),
            Children =
            {
                new TextBlock { Text = "对比视图模式:", VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 6, 0) },
                _modeCombo,
                new Border { Width = 16 },
                new TextBlock { Text = "缩放倍率:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) },
                _zoomSlider,
                new Border { Width = 16 },
                _sliderLabel,
                _blendOrSwipeSlider
            }
        };

        Content = new DockPanel
        {
            Margin = new Thickness(16),
            Children =
            {
                new StackPanel { Children = { toolbar }, [DockPanel.DockProperty] = Dock.Top },
                new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                    Margin = new Thickness(0, 10, 0, 0),
                    Children =
                    {
                        _statsFooter,
                        new StackPanel { Children = { UiKit.MakeButton("关闭", (_, _) => Close()) }, [Grid.ColumnProperty] = 1 }
                    },
                    [DockPanel.DockProperty] = Dock.Bottom
                },
                UiKit.MakeCard(_stageHost, new Thickness(8))
            }
        };

        if (!string.IsNullOrEmpty(explicitLeftFilePath))
        {
            Title = $"CrossSVN - 专业图像差异对比器 - {Path.GetFileName(explicitLeftFilePath)} ↔ {Path.GetFileName(pathOrUrl)}";
            Opened += (_, _) => LoadTwoLocalImages(explicitLeftFilePath, pathOrUrl);
        }
        else
        {
            Opened += async (_, _) => await LoadImagesAsync(pathOrUrl, leftRev, rightRev);
        }
    }

    private void LoadTwoLocalImages(string leftFile, string rightFile)
    {
        try
        {
            _leftTitle = $"{Path.GetFileName(leftFile)} ({leftFile})";
            _rightTitle = $"{Path.GetFileName(rightFile)} ({rightFile})";
            if (File.Exists(leftFile))
            {
                _leftBytes = new FileInfo(leftFile).Length;
                _leftBitmap = DecodeImageFile(leftFile);
            }
            if (File.Exists(rightFile))
            {
                _rightBytes = new FileInfo(rightFile).Length;
                _rightBitmap = DecodeImageFile(rightFile);
            }
            ComputePixelDeltaBitmap();
            UpdateFooterText();
            RebuildStage();
        }
        catch (Exception ex)
        {
            _statsFooter.Text = $"加载图像失败: {ex.Message}";
        }
    }

    private async Task LoadImagesAsync(string pathOrUrl, string? leftRev, string? rightRev)
    {
        var tmpLeft = Path.Combine(Path.GetTempPath(), $"xsvn_imgL_{Guid.NewGuid():N}{Path.GetExtension(pathOrUrl)}");
        var tmpRight = Path.Combine(Path.GetTempPath(), $"xsvn_imgR_{Guid.NewGuid():N}{Path.GetExtension(pathOrUrl)}");

        try
        {
            if (string.IsNullOrEmpty(leftRev) && string.IsNullOrEmpty(rightRev))
            {
                _leftTitle = "基底版本 (BASE)";
                _rightTitle = "本地修改 (Working)";
                await AppRuntime.Instance.Svn.ExportFileAtRevisionAsync(pathOrUrl, "BASE", tmpLeft, "BASE");
                await AppRuntime.Instance.Svn.ExportFileAtRevisionAsync(pathOrUrl, "WORKING", tmpRight);
            }
            else
            {
                var r1 = leftRev ?? "PREV";
                var r2 = rightRev ?? "HEAD";
                var peg = string.Equals(r2, "WORKING", StringComparison.OrdinalIgnoreCase) ? "BASE" : r2;
                _leftTitle = $"r{r1}";
                _rightTitle = $"r{r2}";
                await AppRuntime.Instance.Svn.ExportFileAtRevisionAsync(pathOrUrl, r1, tmpLeft, peg);
                await AppRuntime.Instance.Svn.ExportFileAtRevisionAsync(pathOrUrl, r2, tmpRight, peg);
            }

            if (File.Exists(tmpLeft))
            {
                _leftBytes = new FileInfo(tmpLeft).Length;
                _leftBitmap = DecodeImageFile(tmpLeft);
            }
            if (File.Exists(tmpRight))
            {
                _rightBytes = new FileInfo(tmpRight).Length;
                _rightBitmap = DecodeImageFile(tmpRight);
            }

            ComputePixelDeltaBitmap();
            UpdateFooterText();
            RebuildStage();
        }
        catch (Exception ex)
        {
            _statsFooter.Text = $"加载图像失败: {ex.Message}";
        }
        finally
        {
            try { if (File.Exists(tmpLeft)) File.Delete(tmpLeft); } catch { }
            try { if (File.Exists(tmpRight)) File.Delete(tmpRight); } catch { }
        }
    }

    private async Task ExportBinaryRevisionAsync(string pathOrUrl, string rev, string outFile)
    {
        var target = pathOrUrl.Contains('@') && !pathOrUrl.EndsWith('@') ? $"{pathOrUrl}@{rev}" : pathOrUrl;
        await AppRuntime.Instance.Svn.Executor.ExecuteAsync(
            ["export", "--force", "-r", rev, target, outFile.Contains('@') ? $"{outFile}@" : outFile],
            realmOrRepoUrl: pathOrUrl);
    }

    private void RebuildStage()
    {
        double zoom = _zoomSlider.Value;
        int mode = _modeCombo.SelectedIndex;
        _blendOrSwipeSlider.IsEnabled = mode is 1 or 2;
        _sliderLabel.IsVisible = mode is 1 or 2;
        _blendOrSwipeSlider.IsVisible = mode is 1 or 2;

        if (_leftBitmap is null && _rightBitmap is null)
        {
            _stageHost.Content = new TextBlock { Text = "无可预览图像数据。", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            return;
        }

        if (mode == 0)
        {
            // Mode 1: Side-by-Side Synchronized ScrollViewers
            var svLeft = new ScrollViewer
            {
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                Content = MakeScaledImage(_leftBitmap, zoom)
            };
            var svRight = new ScrollViewer
            {
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                Content = MakeScaledImage(_rightBitmap, zoom)
            };

            bool syncing = false;
            svLeft.ScrollChanged += (_, _) =>
            {
                if (syncing) return;
                syncing = true;
                svRight.Offset = svLeft.Offset;
                syncing = false;
            };
            svRight.ScrollChanged += (_, _) =>
            {
                if (syncing) return;
                syncing = true;
                svLeft.Offset = svRight.Offset;
                syncing = false;
            };

            var rightCol = new DockPanel
            {
                Margin = new Thickness(8, 0, 0, 0),
                Children =
                {
                    new TextBlock { Text = _rightTitle, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 0, 0, 4), [DockPanel.DockProperty] = Dock.Top },
                    svRight
                }
            };
            Grid.SetColumn(rightCol, 1);

            _stageHost.Content = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,*"),
                Children =
                {
                    new DockPanel
                    {
                        Margin = new Thickness(0, 0, 8, 0),
                        Children =
                        {
                            new TextBlock { Text = _leftTitle, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 0, 0, 4), [DockPanel.DockProperty] = Dock.Top },
                            svLeft
                        }
                    },
                    rightCol
                }
            };
        }
        else if (mode == 1)
        {
            // Mode 2: Onion-Skin Alpha Blend
            var baseImg = MakeScaledImage(_leftBitmap, zoom);
            var topImg = MakeScaledImage(_rightBitmap, zoom);
            topImg.Opacity = _blendOrSwipeSlider.Value;

            _stageHost.Content = new ScrollViewer
            {
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                Content = new Panel { Children = { baseImg, topImg }, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            };
        }
        else if (mode == 2)
        {
            // Mode 3: Swipe Curtain Wipe
            var baseImg = MakeScaledImage(_leftBitmap, zoom);
            var topImg = MakeScaledImage(_rightBitmap, zoom);
            double w = (_rightBitmap?.PixelSize.Width ?? 400) * zoom;
            double h = (_rightBitmap?.PixelSize.Height ?? 400) * zoom;
            double splitX = w * _blendOrSwipeSlider.Value;
            topImg.Clip = new RectangleGeometry(new Rect(0, 0, splitX, h));

            var dividerLine = new Border
            {
                Width = 2,
                Height = h,
                Background = Brushes.Red,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(splitX, 0, 0, 0)
            };

            _stageHost.Content = new ScrollViewer
            {
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                Content = new Panel
                {
                    Width = w,
                    Height = h,
                    Children = { baseImg, topImg, dividerLine }
                }
            };
        }
        else
        {
            // Mode 4: Pixel RGB Absolute Difference Heatmap
            _stageHost.Content = new ScrollViewer
            {
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                Content = MakeScaledImage(_pixelDiffBitmap, zoom)
            };
        }
    }

    private static Image MakeScaledImage(IImage? bmp, double zoom)
    {
        if (bmp is null) return new Image();
        return new Image
        {
            Source = bmp,
            Width = bmp.Size.Width * zoom,
            Height = bmp.Size.Height * zoom,
            Stretch = Stretch.Uniform
        };
    }

    private void ComputePixelDeltaBitmap()
    {
        if (_leftBitmap is null || _rightBitmap is null) return;

        int w = Math.Max(_leftBitmap.PixelSize.Width, _rightBitmap.PixelSize.Width);
        int h = Math.Max(_leftBitmap.PixelSize.Height, _rightBitmap.PixelSize.Height);
        if (w <= 0 || h <= 0 || w * h > 16_000_000) return;

        byte[] leftBuf = ExtractBgraPixels(_leftBitmap);
        byte[] rightBuf = ExtractBgraPixels(_rightBitmap);
        int lw = _leftBitmap.PixelSize.Width, lh = _leftBitmap.PixelSize.Height;
        int rw = _rightBitmap.PixelSize.Width, rh = _rightBitmap.PixelSize.Height;

        var wb = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
        using var fb = wb.Lock();
        var outRow = new byte[w * 4];
        int changed = 0;

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                byte lb = 0, lg = 0, lr = 0, la = 0;
                if (x < lw && y < lh)
                {
                    int li = (y * lw + x) * 4;
                    lb = leftBuf[li]; lg = leftBuf[li + 1]; lr = leftBuf[li + 2]; la = leftBuf[li + 3];
                }

                byte rb = 0, rg = 0, rr = 0, ra = 0;
                if (x < rw && y < rh)
                {
                    int ri = (y * rw + x) * 4;
                    rb = rightBuf[ri]; rg = rightBuf[ri + 1]; rr = rightBuf[ri + 2]; ra = rightBuf[ri + 3];
                }

                int delta = Math.Abs(lr - rr) + Math.Abs(lg - rg) + Math.Abs(lb - rb) + Math.Abs(la - ra);
                int oi = x * 4;
                if (delta > 0)
                {
                    changed++;
                    byte intensity = (byte)Math.Clamp(90 + delta, 120, 255);
                    outRow[oi] = 99;        // B
                    outRow[oi + 1] = 46;    // G
                    outRow[oi + 2] = intensity; // Vivid Red/Magenta highlight
                    outRow[oi + 3] = 255;
                }
                else
                {
                    byte gray = (byte)((lr + lg + lb) / 9);
                    outRow[oi] = gray;
                    outRow[oi + 1] = gray;
                    outRow[oi + 2] = gray;
                    outRow[oi + 3] = 255;
                }
            }
            Marshal.Copy(outRow, 0, fb.Address + y * fb.RowBytes, outRow.Length);
        }

        _pixelDiffBitmap = wb;
        _changedPixelCount = changed;
        _changedPixelRatio = (double)changed / (w * h) * 100.0;
    }

    private static byte[] ExtractBgraPixels(Bitmap bmp)
    {
        int w = bmp.PixelSize.Width;
        int h = bmp.PixelSize.Height;
        var buf = new byte[w * h * 4];
        var handle = GCHandle.Alloc(buf, GCHandleType.Pinned);
        try
        {
            bmp.CopyPixels(new PixelRect(0, 0, w, h), handle.AddrOfPinnedObject(), buf.Length, w * 4);
        }
        finally
        {
            handle.Free();
        }
        return buf;
    }

    private void UpdateFooterText()
    {
        var lDim = _leftBitmap is not null ? $"{_leftBitmap.PixelSize.Width}×{_leftBitmap.PixelSize.Height}" : "无";
        var rDim = _rightBitmap is not null ? $"{_rightBitmap.PixelSize.Width}×{_rightBitmap.PixelSize.Height}" : "无";
        long deltaBytes = _rightBytes - _leftBytes;
        string sign = deltaBytes >= 0 ? "+" : "";

        _statsFooter.Text =
            $"{_leftTitle}: {lDim} ({UiKit.FormatBytes(_leftBytes)})  vs  {_rightTitle}: {rDim} ({UiKit.FormatBytes(_rightBytes)}, 体积变化 {sign}{UiKit.FormatBytes(Math.Abs(deltaBytes))})  |  " +
            $"差异像素: {_changedPixelCount:N0} px ({_changedPixelRatio:F2}%)";
    }

    private static Bitmap? DecodeImageFile(string path)
    {
        if (Path.GetExtension(path).Equals(".tga", StringComparison.OrdinalIgnoreCase))
            return TryDecodeTga(path);
        using var fs = File.OpenRead(path);
        return new Bitmap(fs);
    }

    /// <summary>
    /// Lightweight uncompressed Truevision 24/32-bit TGA game texture decoder.
    /// </summary>
    private static Bitmap? TryDecodeTga(string path)
    {
        var data = File.ReadAllBytes(path);
        if (data.Length < 18) return null;
        int idLen = data[0];
        int imageType = data[2];
        int width = BitConverter.ToUInt16(data, 12);
        int height = BitConverter.ToUInt16(data, 14);
        int bpp = data[16];
        bool topOrigin = (data[17] & 0x20) != 0;

        if (imageType != 2 || (bpp != 24 && bpp != 32) || width <= 0 || height <= 0)
            return null;

        int bytesPerPixel = bpp / 8;
        int offset = 18 + idLen;
        var wb = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
        using var fb = wb.Lock();
        var rowBuf = new byte[width * 4];

        for (int y = 0; y < height; y++)
        {
            int dstY = topOrigin ? y : (height - 1 - y);
            for (int x = 0; x < width && offset + bytesPerPixel <= data.Length; x++)
            {
                rowBuf[x * 4] = data[offset];
                rowBuf[x * 4 + 1] = data[offset + 1];
                rowBuf[x * 4 + 2] = data[offset + 2];
                rowBuf[x * 4 + 3] = bytesPerPixel == 4 ? data[offset + 3] : (byte)255;
                offset += bytesPerPixel;
            }
            Marshal.Copy(rowBuf, 0, fb.Address + dstY * fb.RowBytes, rowBuf.Length);
        }
        return wb;
    }
}
