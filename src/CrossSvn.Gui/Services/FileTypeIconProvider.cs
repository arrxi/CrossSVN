using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace CrossSvn.Gui.Services;

/// <summary>
/// Provides crisp 16x16 file/folder type icons matching TortoiseSVN's file lists:
/// - On Windows: extracts and caches native Shell file-type icons via SHGetFileInfoW (SHGFI_USEFILEATTRIBUTES, zero disk I/O).
/// - On macOS / Linux (or fallback): renders clean theme-aware vector PathIcons grouped by file category.
/// </summary>
public static class FileTypeIconProvider
{
    private static readonly ConcurrentDictionary<string, Bitmap?> NativeIconCache = new(StringComparer.OrdinalIgnoreCase);

    // Crisp 16x16-viewBox vector paths for cross-platform fallback
    private const string FolderSvgPath =
        "M1.5 3A1.5 1.5 0 0 1 3 1.5h3.38a1.5 1.5 0 0 1 1.06.44l1.12 1.12c.28.28.66.44 1.06.44H13A1.5 1.5 0 0 1 14.5 5v7.5A1.5 1.5 0 0 1 13 14H3a1.5 1.5 0 0 1-1.5-1.5V3z";
    private const string CodeFileSvgPath =
        "M3 1.5h6.5L13 5v9.5H3V1.5zm6 1V5.5h3M5.5 8.5L4 10l1.5 1.5M10.5 8.5L12 10l-1.5 1.5M8.5 8L7.5 12";
    private const string TextFileSvgPath =
        "M3 1.5h6.5L13 5v9.5H3V1.5zm2 5h6M5 9h6M5 11.5h4";
    private const string ImageFileSvgPath =
        "M2.5 2.5h11v11h-11v-11zm1.5 8.5l2.5-3 2 2.5 1.5-1.5 2 2H4zm2-5.5a1 1 0 1 0 0 2 1 1 0 0 0 0-2z";
    private const string BinaryFileSvgPath =
        "M3 1.5h6.5L13 5v9.5H3V1.5zm5 5.5a2 2 0 1 0 0 4 2 2 0 0 0 0-4z";
    private const string GenericFileSvgPath =
        "M3 1.5h6.5L13 5v9.5H3V1.5z";

    public static Control CreateIconControl(string path, bool isDirectory, double size = 15)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var bmp = GetWindowsShellIcon(path, isDirectory);
            if (bmp is not null)
            {
                return new Image
                {
                    Source = bmp,
                    Width = size,
                    Height = size,
                    Stretch = Stretch.Uniform,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 5, 0)
                };
            }
        }

        return CreateVectorFallbackIcon(path, isDirectory, size);
    }

    private static Control CreateVectorFallbackIcon(string path, bool isDirectory, double size)
    {
        string svgData;
        string brushKey;
        if (isDirectory)
        {
            svgData = FolderSvgPath;
            brushKey = "WarnTextBrush";
        }
        else
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            switch (ext)
            {
                case ".cs" or ".csproj" or ".sln" or ".cpp" or ".c" or ".h" or ".hpp" or ".ts" or ".tsx" or ".js" or ".jsx"
                    or ".py" or ".java" or ".go" or ".rs" or ".swift" or ".kt" or ".xml" or ".json" or ".axaml" or ".xaml"
                    or ".html" or ".css" or ".scss" or ".shader" or ".hlsl" or ".glsl" or ".sql":
                    svgData = CodeFileSvgPath;
                    brushKey = "AccentRevBrush";
                    break;
                case ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".ico" or ".svg" or ".webp" or ".psd" or ".tga" or ".dds":
                    svgData = ImageFileSvgPath;
                    brushKey = "SuccessTextBrush";
                    break;
                case ".dll" or ".exe" or ".so" or ".dylib" or ".a" or ".lib" or ".bin" or ".pdb" or ".unitypackage" or ".asset":
                    svgData = BinaryFileSvgPath;
                    brushKey = "MutedTextBrush";
                    break;
                case ".txt" or ".md" or ".mat" or ".meta" or ".yaml" or ".yml" or ".ini" or ".cfg" or ".csv" or ".log"
                    or ".sh" or ".ps1" or ".bat" or ".cmd" or ".prefab" or ".unity" or ".controller" or ".anim":
                    svgData = TextFileSvgPath;
                    brushKey = "MutedTextBrush";
                    break;
                default:
                    svgData = GenericFileSvgPath;
                    brushKey = "MutedTextBrush";
                    break;
            }
        }

        var icon = new PathIcon
        {
            Data = Geometry.Parse(svgData),
            Width = size - 1,
            Height = size - 1,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5, 0)
        };
        icon[!PathIcon.ForegroundProperty] = new DynamicResourceExtension(brushKey);
        return icon;
    }

    private static Bitmap? GetWindowsShellIcon(string path, bool isDirectory)
    {
        var key = isDirectory ? ":DIR" : Path.GetExtension(path).ToLowerInvariant();
        return NativeIconCache.GetOrAdd(key, k =>
        {
            try
            {
                return ExtractWindowsShellIconBitmap(k);
            }
            catch
            {
                return null;
            }
        });
    }

    private static Bitmap? ExtractWindowsShellIconBitmap(string cacheKey)
    {
        bool isDir = cacheKey == ":DIR";
        string queryName = isDir ? "folder" : (string.IsNullOrEmpty(cacheKey) ? "file" : "file" + cacheKey);
        uint fileAttrs = isDir ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;
        uint flags = SHGFI_ICON | SHGFI_SMALLICON | SHGFI_USEFILEATTRIBUTES;

        var shfi = new SHFILEINFOW();
        IntPtr res = SHGetFileInfoW(queryName, fileAttrs, ref shfi, (uint)Marshal.SizeOf<SHFILEINFOW>(), flags);
        if (res == IntPtr.Zero || shfi.hIcon == IntPtr.Zero)
            return null;

        try
        {
            return HIconToAvaloniaBitmap(shfi.hIcon);
        }
        finally
        {
            DestroyIcon(shfi.hIcon);
        }
    }

    private static Bitmap? HIconToAvaloniaBitmap(IntPtr hIcon)
    {
        if (!GetIconInfo(hIcon, out var iconInfo))
            return null;

        try
        {
            IntPtr hBmp = iconInfo.hbmColor != IntPtr.Zero ? iconInfo.hbmColor : iconInfo.hbmMask;
            if (hBmp == IntPtr.Zero)
                return null;

            if (GetObjectW(hBmp, Marshal.SizeOf<BITMAP>(), out var bm) == 0 || bm.bmWidth <= 0 || bm.bmHeight <= 0)
                return null;

            int width = bm.bmWidth;
            int height = iconInfo.hbmColor != IntPtr.Zero ? bm.bmHeight : bm.bmHeight / 2;
            if (height <= 0) height = width;

            int byteCount = width * height * 4;
            var pixels = new byte[byteCount];

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BI_RGB
                }
            };

            IntPtr hdc = GetDC(IntPtr.Zero);
            try
            {
                if (iconInfo.hbmColor != IntPtr.Zero)
                {
                    int lines = GetDIBits(hdc, iconInfo.hbmColor, 0, (uint)height, pixels, ref bmi, DIB_RGB_COLORS);
                    if (lines == 0)
                        return null;

                    // Check if the icon has an alpha channel; if all alpha bytes are 0, derive alpha from hbmMask
                    bool hasAlpha = false;
                    for (int i = 3; i < pixels.Length; i += 4)
                    {
                        if (pixels[i] != 0)
                        {
                            hasAlpha = true;
                            break;
                        }
                    }

                    if (!hasAlpha && iconInfo.hbmMask != IntPtr.Zero)
                    {
                        var maskPixels = new byte[byteCount];
                        if (GetDIBits(hdc, iconInfo.hbmMask, 0, (uint)height, maskPixels, ref bmi, DIB_RGB_COLORS) > 0)
                        {
                            for (int i = 0; i < pixels.Length; i += 4)
                            {
                                // Mask bit == 0 means opaque pixel; non-zero means transparent
                                pixels[i + 3] = maskPixels[i] == 0 ? (byte)255 : (byte)0;
                            }
                        }
                        else
                        {
                            for (int i = 3; i < pixels.Length; i += 4)
                                pixels[i] = 255;
                        }
                    }
                }
                else
                {
                    // Monochrome icon fallback
                    for (int i = 3; i < pixels.Length; i += 4)
                        pixels[i] = 255;
                }
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, hdc);
            }

            var wb = new WriteableBitmap(
                new PixelSize(width, height),
                new Vector(96, 96),
                PixelFormat.Bgra8888,
                AlphaFormat.Unpremul);

            using (var fb = wb.Lock())
            {
                int srcStride = width * 4;
                if (fb.RowBytes == srcStride)
                {
                    Marshal.Copy(pixels, 0, fb.Address, pixels.Length);
                }
                else
                {
                    for (int y = 0; y < height; y++)
                        Marshal.Copy(pixels, y * srcStride, fb.Address + y * fb.RowBytes, srcStride);
                }
            }

            return wb;
        }
        finally
        {
            if (iconInfo.hbmColor != IntPtr.Zero) DeleteObject(iconInfo.hbmColor);
            if (iconInfo.hbmMask != IntPtr.Zero) DeleteObject(iconInfo.hbmMask);
        }
    }

    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_SMALLICON = 0x000000001;
    private const uint SHGFI_USEFILEATTRIBUTES = 0x000000010;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFOW
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfoW(string pszPath, uint dwFileAttributes, ref SHFILEINFOW psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetObjectW(IntPtr hgdiobj, int cbBuffer, out BITMAP lpvObject);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbmp, uint uStartScan, uint cScanLines, [Out] byte[] lpvBits, ref BITMAPINFO lpbi, uint uUsage);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);
}
