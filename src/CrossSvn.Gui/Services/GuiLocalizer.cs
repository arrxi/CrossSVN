using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;
using Avalonia.Platform;
using Avalonia.VisualTree;

namespace CrossSvn.Gui.Services;

/// <summary>
/// Live, reversible, binding-safe UI Localization Engine supporting <c>zh-CN</c>, <c>zh-TW</c>, and <c>en-US</c>:
/// - Captures original <c>zh-CN</c> source strings in attached properties and applies translations via <see cref="AvaloniaObject.SetCurrentValue{T}"/>
///   so active Avalonia bindings (e.g. virtualized DataGrid / ListBox cells) are never detached.
/// - Switches all currently open windows, tabs, buttons, checkboxes, column headers, context menus, tooltips, watermarks,
///   and modal dialogs immediately in place without requiring an application restart.
/// </summary>
public static class GuiLocalizer
{
    public static readonly AttachedProperty<string?> OriginalTextProperty =
        AvaloniaProperty.RegisterAttached<AvaloniaObject, string?>("OriginalText", typeof(GuiLocalizer));

    public static readonly AttachedProperty<string?> OriginalContentProperty =
        AvaloniaProperty.RegisterAttached<AvaloniaObject, string?>("OriginalContent", typeof(GuiLocalizer));

    public static readonly AttachedProperty<string?> OriginalHeaderProperty =
        AvaloniaProperty.RegisterAttached<AvaloniaObject, string?>("OriginalHeader", typeof(GuiLocalizer));

    public static readonly AttachedProperty<string?> OriginalTitleProperty =
        AvaloniaProperty.RegisterAttached<AvaloniaObject, string?>("OriginalTitle", typeof(GuiLocalizer));

    public static readonly AttachedProperty<string?> OriginalWatermarkProperty =
        AvaloniaProperty.RegisterAttached<AvaloniaObject, string?>("OriginalWatermark", typeof(GuiLocalizer));

    public static readonly AttachedProperty<string?> OriginalTipProperty =
        AvaloniaProperty.RegisterAttached<AvaloniaObject, string?>("OriginalTip", typeof(GuiLocalizer));

    private static readonly List<WeakReference<Window>> OpenWindows = [];
    private static bool _initialized;

    [ThreadStatic]
    private static bool _suppressHook;

    public static string CurrentLanguage { get; private set; } = "zh-CN";

    private static readonly HashSet<string> RawConfigOptionTokens = new(StringComparer.Ordinal)
    {
        "zh-CN", "zh-TW", "en-US", "System", "Dark", "Light", "*"
    };

    public static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;

        Window.TitleProperty.Changed.AddClassHandler<Window>((win, e) =>
        {
            if (_suppressHook) return;
            var raw = e.NewValue as string;
            win.SetValue(OriginalTitleProperty, raw);
            if (IsDefaultZhCn || string.IsNullOrWhiteSpace(raw)) return;
            var loc = Translate(raw, CurrentLanguage);
            if (!string.Equals(loc, raw, StringComparison.Ordinal))
            {
                WithSuppressed(() => win.SetCurrentValue(Window.TitleProperty, loc));
            }
        });

        TextBlock.TextProperty.Changed.AddClassHandler<TextBlock>((tb, e) =>
        {
            if (_suppressHook) return;
            var raw = e.NewValue as string;
            tb.SetValue(OriginalTextProperty, raw);
            if (IsDefaultZhCn || string.IsNullOrWhiteSpace(raw)) return;
            var loc = Translate(raw, CurrentLanguage);
            if (!string.Equals(loc, raw, StringComparison.Ordinal))
            {
                WithSuppressed(() => tb.SetCurrentValue(TextBlock.TextProperty, loc));
            }
        });

        ContentControl.ContentProperty.Changed.AddClassHandler<ContentControl>((cc, e) =>
        {
            if (_suppressHook || cc is Window) return;
            if (e.NewValue is not string raw) return;
            if (RawConfigOptionTokens.Contains(raw)) return;

            cc.SetValue(OriginalContentProperty, raw);
            if (IsDefaultZhCn || string.IsNullOrWhiteSpace(raw)) return;
            var loc = Translate(raw, CurrentLanguage);
            if (!string.Equals(loc, raw, StringComparison.Ordinal))
            {
                WithSuppressed(() => cc.SetCurrentValue(ContentControl.ContentProperty, loc));
            }
        });

        HeaderedContentControl.HeaderProperty.Changed.AddClassHandler<HeaderedContentControl>((hcc, e) =>
        {
            if (_suppressHook) return;
            if (e.NewValue is not string raw) return;

            hcc.SetValue(OriginalHeaderProperty, raw);
            if (IsDefaultZhCn || string.IsNullOrWhiteSpace(raw)) return;
            var loc = Translate(raw, CurrentLanguage);
            if (!string.Equals(loc, raw, StringComparison.Ordinal))
            {
                WithSuppressed(() => hcc.SetCurrentValue(HeaderedContentControl.HeaderProperty, loc));
            }
        });

        HeaderedSelectingItemsControl.HeaderProperty.Changed.AddClassHandler<HeaderedSelectingItemsControl>((hsic, e) =>
        {
            if (_suppressHook) return;
            if (e.NewValue is not string raw) return;

            hsic.SetValue(OriginalHeaderProperty, raw);
            if (IsDefaultZhCn || string.IsNullOrWhiteSpace(raw)) return;
            var loc = Translate(raw, CurrentLanguage);
            if (!string.Equals(loc, raw, StringComparison.Ordinal))
            {
                WithSuppressed(() => hsic.SetCurrentValue(HeaderedSelectingItemsControl.HeaderProperty, loc));
            }
        });

        MenuItem.HeaderProperty.Changed.AddClassHandler<MenuItem>((mi, e) =>
        {
            if (_suppressHook) return;
            if (e.NewValue is not string raw) return;

            mi.SetValue(OriginalHeaderProperty, raw);
            if (IsDefaultZhCn || string.IsNullOrWhiteSpace(raw)) return;
            var loc = Translate(raw, CurrentLanguage);
            if (!string.Equals(loc, raw, StringComparison.Ordinal))
            {
                WithSuppressed(() => mi.SetCurrentValue(MenuItem.HeaderProperty, loc));
            }
        });

        TextBox.WatermarkProperty.Changed.AddClassHandler<TextBox>((box, e) =>
        {
            if (_suppressHook) return;
            var raw = e.NewValue as string;
            box.SetValue(OriginalWatermarkProperty, raw);
            if (IsDefaultZhCn || string.IsNullOrWhiteSpace(raw)) return;
            var loc = Translate(raw, CurrentLanguage);
            if (!string.Equals(loc, raw, StringComparison.Ordinal))
            {
                WithSuppressed(() => box.SetCurrentValue(TextBox.WatermarkProperty, loc));
            }
        });

        ComboBox.PlaceholderTextProperty.Changed.AddClassHandler<ComboBox>((cb, e) =>
        {
            if (_suppressHook) return;
            var raw = e.NewValue as string;
            cb.SetValue(OriginalWatermarkProperty, raw);
            if (IsDefaultZhCn || string.IsNullOrWhiteSpace(raw)) return;
            var loc = Translate(raw, CurrentLanguage);
            if (!string.Equals(loc, raw, StringComparison.Ordinal))
            {
                WithSuppressed(() => cb.SetCurrentValue(ComboBox.PlaceholderTextProperty, loc));
            }
        });

        ToolTip.TipProperty.Changed.AddClassHandler<Control>((ctrl, e) =>
        {
            if (_suppressHook) return;
            if (e.NewValue is not string raw) return;

            ctrl.SetValue(OriginalTipProperty, raw);
            if (IsDefaultZhCn || string.IsNullOrWhiteSpace(raw)) return;
            var loc = Translate(raw, CurrentLanguage);
            if (!string.Equals(loc, raw, StringComparison.Ordinal))
            {
                WithSuppressed(() => ToolTip.SetTip(ctrl, loc));
            }
        });
    }

    public static bool IsDefaultZhCn =>
        string.Equals(CurrentLanguage, "zh-CN", StringComparison.OrdinalIgnoreCase);

    public static string NormalizeLanguageCode(string? lang)
    {
        if (string.IsNullOrWhiteSpace(lang)) return "zh-CN";
        if (lang.StartsWith("en", StringComparison.OrdinalIgnoreCase)) return "en-US";
        if (lang.Equals("zh-TW", StringComparison.OrdinalIgnoreCase) ||
            lang.Equals("zh-HK", StringComparison.OrdinalIgnoreCase) ||
            lang.Contains("Hant", StringComparison.OrdinalIgnoreCase))
            return "zh-TW";
        return "zh-CN";
    }

    public static string GetOriginalTitle(Window win)
        => win.GetValue(OriginalTitleProperty) ?? win.Title ?? string.Empty;

    public static void SetOriginalTitle(Window win, string title)
    {
        win.SetValue(OriginalTitleProperty, title);
        WithSuppressed(() =>
        {
            win.SetCurrentValue(Window.TitleProperty, IsDefaultZhCn ? title : Translate(title, CurrentLanguage));
        });
    }

    public static void SetLanguage(string? language)
    {
        var normalized = NormalizeLanguageCode(language);
        CurrentLanguage = normalized;

        try
        {
            var culture = CultureInfo.GetCultureInfo(normalized);
            CultureInfo.DefaultThreadCurrentUICulture = culture;
            CultureInfo.CurrentUICulture = culture;
        }
        catch { }

        RefreshAllOpenWindows();
    }

    public static void RegisterAndLocalizeWindow(Window win)
    {
        CleanupDeadWindows();
        if (!OpenWindows.Any(w => w.TryGetTarget(out var target) && ReferenceEquals(target, win)))
        {
            OpenWindows.Add(new WeakReference<Window>(win));
            win.Closed += (_, _) => CleanupDeadWindows();
        }

        LocalizeWindow(win);
    }

    public static void RefreshAllOpenWindows()
    {
        var visited = new HashSet<Window>();

        if (Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
        {
            foreach (var w in desktop.Windows.ToList())
            {
                if (visited.Add(w))
                    LocalizeWindow(w);
            }
        }

        CleanupDeadWindows();
        foreach (var wr in OpenWindows.ToList())
        {
            if (wr.TryGetTarget(out var w) && visited.Add(w))
                LocalizeWindow(w);
        }
    }

    public static void LocalizeWindow(Window win)
    {
        WithSuppressed(() =>
        {
            var origTitle = win.GetValue(OriginalTitleProperty) ?? win.Title;
            if (origTitle is not null)
            {
                win.SetValue(OriginalTitleProperty, origTitle);
                win.SetCurrentValue(Window.TitleProperty, IsDefaultZhCn ? origTitle : Translate(origTitle, CurrentLanguage));
            }

            var visitedObjects = new HashSet<AvaloniaObject>();
            LocalizeSubtree(win, visitedObjects);
        });
    }

    private static void LocalizeSubtree(AvaloniaObject root, HashSet<AvaloniaObject> visited)
    {
        if (!visited.Add(root)) return;

        if (root is Control ctrl)
        {
            var origTip = ctrl.GetValue(OriginalTipProperty) ?? (ToolTip.GetTip(ctrl) as string);
            if (!string.IsNullOrEmpty(origTip))
            {
                ctrl.SetValue(OriginalTipProperty, origTip);
                ToolTip.SetTip(ctrl, IsDefaultZhCn ? origTip : Translate(origTip, CurrentLanguage));
            }

            if (ctrl.ContextMenu is not null)
            {
                LocalizeMenuItems(ctrl.ContextMenu.Items, visited);
            }
        }

        switch (root)
        {
            case TextBlock tb:
            {
                var orig = tb.GetValue(OriginalTextProperty) ?? tb.Text;
                if (!string.IsNullOrEmpty(orig))
                {
                    tb.SetValue(OriginalTextProperty, orig);
                    tb.SetCurrentValue(TextBlock.TextProperty, IsDefaultZhCn ? orig : Translate(orig, CurrentLanguage));
                }
                break;
            }
            case TextBox box:
            {
                var origWm = box.GetValue(OriginalWatermarkProperty) ?? box.Watermark;
                if (!string.IsNullOrEmpty(origWm))
                {
                    box.SetValue(OriginalWatermarkProperty, origWm);
                    box.SetCurrentValue(TextBox.WatermarkProperty, IsDefaultZhCn ? origWm : Translate(origWm, CurrentLanguage));
                }
                break;
            }
            case ComboBox cb:
            {
                var origPh = cb.GetValue(OriginalWatermarkProperty) ?? cb.PlaceholderText;
                if (!string.IsNullOrEmpty(origPh))
                {
                    cb.SetValue(OriginalWatermarkProperty, origPh);
                    cb.SetCurrentValue(ComboBox.PlaceholderTextProperty, IsDefaultZhCn ? origPh : Translate(origPh, CurrentLanguage));
                }
                break;
            }
            case DataGrid dg:
            {
                foreach (var col in dg.Columns)
                {
                    var origHdr = col.GetValue(OriginalHeaderProperty) ?? (col.Header as string);
                    if (!string.IsNullOrEmpty(origHdr))
                    {
                        col.SetValue(OriginalHeaderProperty, origHdr);
                        col.Header = IsDefaultZhCn ? origHdr : Translate(origHdr, CurrentLanguage);
                    }
                }
                break;
            }
        }

        if (root is MenuItem mi)
        {
            var orig = mi.GetValue(OriginalHeaderProperty) ?? (mi.Header as string);
            if (!string.IsNullOrEmpty(orig))
            {
                mi.SetValue(OriginalHeaderProperty, orig);
                mi.SetCurrentValue(MenuItem.HeaderProperty, IsDefaultZhCn ? orig : Translate(orig, CurrentLanguage));
            }
            LocalizeMenuItems(mi.Items, visited);
        }
        else if (root is HeaderedSelectingItemsControl hsic)
        {
            var orig = hsic.GetValue(OriginalHeaderProperty) ?? (hsic.Header as string);
            if (!string.IsNullOrEmpty(orig))
            {
                hsic.SetValue(OriginalHeaderProperty, orig);
                hsic.SetCurrentValue(HeaderedSelectingItemsControl.HeaderProperty, IsDefaultZhCn ? orig : Translate(orig, CurrentLanguage));
            }
        }
        else if (root is HeaderedContentControl hcc)
        {
            var orig = hcc.GetValue(OriginalHeaderProperty) ?? (hcc.Header as string);
            if (!string.IsNullOrEmpty(orig))
            {
                hcc.SetValue(OriginalHeaderProperty, orig);
                hcc.SetCurrentValue(HeaderedContentControl.HeaderProperty, IsDefaultZhCn ? orig : Translate(orig, CurrentLanguage));
            }
        }

        if (root is ContentControl cc && cc is not Window)
        {
            var orig = cc.GetValue(OriginalContentProperty) ?? (cc.Content as string);
            if (!string.IsNullOrEmpty(orig) && !RawConfigOptionTokens.Contains(orig))
            {
                cc.SetValue(OriginalContentProperty, orig);
                cc.SetCurrentValue(ContentControl.ContentProperty, IsDefaultZhCn ? orig : Translate(orig, CurrentLanguage));
            }
        }

        if (root is Visual vis)
        {
            foreach (var child in vis.GetVisualChildren())
                LocalizeSubtree(child, visited);
        }

        if (root is ILogical logical)
        {
            foreach (var lChild in logical.LogicalChildren)
            {
                if (lChild is AvaloniaObject ao)
                    LocalizeSubtree(ao, visited);
            }
        }
    }

    private static void LocalizeMenuItems(System.Collections.IEnumerable items, HashSet<AvaloniaObject> visited)
    {
        foreach (var item in items)
        {
            if (item is AvaloniaObject ao)
                LocalizeSubtree(ao, visited);
        }
    }

    private static void CleanupDeadWindows()
    {
        OpenWindows.RemoveAll(wr => !wr.TryGetTarget(out _));
    }

    private static void WithSuppressed(Action action)
    {
        bool prev = _suppressHook;
        _suppressHook = true;
        try { action(); }
        finally { _suppressHook = prev; }
    }

    // =========================================================================
    // External JSON Locale Resource Tables (Assets/Locales/{lang}.json)
    // =========================================================================

    private static readonly object LocaleSync = new();
    private static bool _localesLoaded;
    private static readonly Dictionary<string, Dictionary<string, string>> LocaleTables = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> ReverseValueToKey = new(StringComparer.Ordinal);

    private static void EnsureLocalesLoaded()
    {
        if (_localesLoaded) return;
        lock (LocaleSync)
        {
            if (_localesLoaded) return;
            foreach (var lang in new[] { "zh-CN", "zh-TW", "en-US" })
            {
                var table = LoadLocaleJson(lang);
                LocaleTables[lang] = table;
                foreach (var kv in table)
                {
                    if (!string.IsNullOrEmpty(kv.Value))
                        ReverseValueToKey.TryAdd(kv.Value, kv.Key);
                }
            }
            _localesLoaded = true;
        }
    }

    private static Dictionary<string, string> LoadLocaleJson(string lang)
    {
        try
        {
            var diskPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Locales", $"{lang}.json");
            if (File.Exists(diskPath))
            {
                var json = File.ReadAllText(diskPath, Encoding.UTF8);
                return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new(StringComparer.Ordinal);
            }
        }
        catch { }

        try
        {
            var uri = new Uri($"avares://CrossSVN/Assets/Locales/{lang}.json");
            if (AssetLoader.Exists(uri))
            {
                using var stream = AssetLoader.Open(uri);
                return JsonSerializer.Deserialize<Dictionary<string, string>>(stream) ?? new(StringComparer.Ordinal);
            }
        }
        catch { }

        return new(StringComparer.Ordinal);
    }

    /// <summary>
    /// Resolves a localization key from external JSON locale files (<c>Assets/Locales/{lang}.json</c>).
    /// </summary>
    public static string L(string key)
    {
        EnsureLocalesLoaded();
        if (LocaleTables.TryGetValue(CurrentLanguage, out var curTable) && curTable.TryGetValue(key, out var val))
            return val;
        if (LocaleTables.TryGetValue("zh-CN", out var fallbackTable) && fallbackTable.TryGetValue(key, out var zhVal))
            return zhVal;
        return key;
    }

    /// <summary>
    /// Resolves a format-string localization key from external JSON locale files and formats it with <paramref name="args"/>.
    /// </summary>
    public static string Format(string key, params object?[] args)
    {
        var template = L(key);
        try
        {
            return string.Format(CultureInfo.CurrentCulture, template, args);
        }
        catch
        {
            return template;
        }
    }

    // =========================================================================
    // Core String Translation Engine (zh-CN -> en-US / zh-TW)
    // =========================================================================

    public static string T(string keyOrZhCnText)
    {
        EnsureLocalesLoaded();
        if (LocaleTables.TryGetValue("zh-CN", out var zhTable) && zhTable.ContainsKey(keyOrZhCnText))
            return L(keyOrZhCnText);

        return IsDefaultZhCn ? keyOrZhCnText : Translate(keyOrZhCnText, CurrentLanguage);
    }

    public static string Translate(string text, string? lang = null)
    {
        EnsureLocalesLoaded();
        var targetLang = NormalizeLanguageCode(lang ?? CurrentLanguage);
        if (string.IsNullOrWhiteSpace(text))
            return text;

        // Preserve Multi-Repo badge prefix `[● alias] ` and dirty marker `* `
        string badgePrefix = string.Empty;
        string body = text;
        if (body.StartsWith("[● ", StringComparison.Ordinal))
        {
            int closeIdx = body.IndexOf("] ", StringComparison.Ordinal);
            if (closeIdx > 2)
            {
                badgePrefix = body[..(closeIdx + 2)];
                body = body[(closeIdx + 2)..];
            }
        }
        if (body.StartsWith("* ", StringComparison.Ordinal))
        {
            badgePrefix += "* ";
            body = body[2..];
        }

        // Direct external JSON locale table lookup (supports bidirectional live switching across zh-CN / zh-TW / en-US)
        if (ReverseValueToKey.TryGetValue(body, out var resourceKey) &&
            LocaleTables.TryGetValue(targetLang, out var targetTable) &&
            targetTable.TryGetValue(resourceKey, out var localizedFromJson))
        {
            return badgePrefix.Length > 0 ? badgePrefix + localizedFromJson : localizedFromJson;
        }

        if (targetLang == "zh-CN")
            return text;

        // Skip pure filesystem paths or URLs that have no UI wrapper around them
        if (IsPurePathOrUrl(body))
            return text;

        string translated = targetLang == "zh-TW"
            ? TranslateToTraditionalChinese(body)
            : TranslateToEnglish(body);

        return badgePrefix.Length > 0 ? badgePrefix + translated : translated;
    }

    private static bool IsPurePathOrUrl(string s)
    {
        if (!ContainsChinese(s))
            return true;

        var trimmed = s.Trim();
        if (trimmed.Contains(" - CrossSVN", StringComparison.Ordinal) ||
            trimmed.StartsWith("CrossSVN - ", StringComparison.Ordinal) ||
            trimmed.Contains(" (本地工作副本)", StringComparison.Ordinal) ||
            trimmed.Contains(" (新增文件", StringComparison.Ordinal) ||
            trimmed.Contains(" (已删除)", StringComparison.Ordinal) ||
            trimmed.Contains(" (此版本前尚不存在)", StringComparison.Ordinal))
        {
            return false;
        }

        // Windows path `C:\...` or `\\server\...` without spaces/separators used by UI banners
        if (trimmed.Length >= 3 && char.IsLetter(trimmed[0]) && trimmed[1] == ':' && (trimmed[2] == '\\' || trimmed[2] == '/') &&
            !trimmed.Contains(" | ", StringComparison.Ordinal) && !trimmed.Contains("：", StringComparison.Ordinal))
        {
            return true;
        }

        if ((trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
             trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
             trimmed.StartsWith("svn://", StringComparison.OrdinalIgnoreCase) ||
             trimmed.StartsWith("svn+ssh://", StringComparison.OrdinalIgnoreCase) ||
             trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) &&
            !trimmed.Contains(' '))
        {
            return true;
        }

        // Repository relative path like `/trunk/策划表/ActBoss.csv`
        if (trimmed.StartsWith('/') && !trimmed.Contains(' ') && !trimmed.Contains('：'))
            return true;

        return false;
    }

    private static bool ContainsChinese(string s)
    {
        foreach (char c in s)
        {
            if (c is >= '\u4E00' and <= '\u9FFF')
                return true;
        }
        return false;
    }

    // -------------------------------------------------------------------------
    // zh-TW (Traditional Chinese — Taiwan / HK Idiomatic Terminology + CJK Map)
    // -------------------------------------------------------------------------

    private const uint LCMAP_TRADITIONAL_CHINESE = 0x04000000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int LCMapStringEx(
        string lpLocaleName,
        uint dwMapFlags,
        string lpSrcStr,
        int cchSrc,
        StringBuilder lpDestStr,
        int cchDest,
        IntPtr lpVersionInformation,
        IntPtr lpReserved,
        IntPtr sortHandle);

    private static readonly Regex PathOrUrlTokenRegex = new(
        @"(?:[A-Za-z]:[\\/][^\s""'<>|()（）]+|(?:https?|svn(?:\+ssh)?|file)://[^\s""'<>|()（）]+)",
        RegexOptions.Compiled);

    private static readonly (string Simp, string Trad)[] ZhTwTermOverrides =
    [
        ("控制中心与偏好设置", "控制中心與偏好設定"),
        ("偏好设置", "偏好設定"),
        ("保存偏好配置", "儲存偏好設定"),
        ("工作副本", "工作複本"),
        ("版本库", "儲存庫"),
        ("远端仓库", "遠端儲存庫"),
        ("仓库", "儲存庫"),
        ("检出", "簽出"),
        ("剪贴板", "剪貼簿"),
        ("废纸篓", "資源回收筒"),
        ("文件夹", "資料夾"),
        ("默认", "預設"),
        ("信息", "資訊"),
        ("缓存", "快取"),
        ("字节", "位元組"),
        ("菜单", "選單"),
        ("设置", "設定"),
        ("配置", "設定"),
        ("搜索", "搜尋"),
        ("查找", "尋找"),
        ("刷新", "重新整理"),
        ("打开方式", "開啟檔案"),
        ("打开", "開啟"),
        ("关闭", "關閉"),
        ("保存", "儲存"),
        ("加载", "載入"),
        ("创建补丁", "建立修補檔"),
        ("创建", "建立"),
        ("导出", "匯出"),
        ("撤销添加", "復原加入"),
        ("增加到忽略列表", "加入至忽略清單"),
        ("获取锁定", "取得鎖定"),
        ("贮藏", "擱置"),
        ("程序", "程式"),
        ("软件", "軟體"),
        ("代码", "程式碼"),
        ("字节序", "位元組序"),
        ("小端序", "小端序 (Little-Endian)"),
        ("大端序", "大端序 (Big-Endian)")
    ];

    private static string TranslateToTraditionalChinese(string input)
    {
        // Protect embedded disk paths & URLs so directory names on disk are never altered
        var tokens = new List<string>();
        var masked = PathOrUrlTokenRegex.Replace(input, m =>
        {
            string key = $"\uE000{tokens.Count}\uE001";
            tokens.Add(m.Value);
            return key;
        });

        var s = masked;
        foreach (var (simp, trad) in ZhTwTermOverrides)
            s = s.Replace(simp, trad, StringComparison.Ordinal);

        s = ConvertSimplifiedCharsToTraditional(s);

        for (int i = 0; i < tokens.Count; i++)
            s = s.Replace($"\uE000{i}\uE001", tokens[i], StringComparison.Ordinal);

        return s;
    }

    private static string ConvertSimplifiedCharsToTraditional(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            try
            {
                var sb = new StringBuilder(s.Length + 8);
                int len = LCMapStringEx("zh-CN", LCMAP_TRADITIONAL_CHINESE, s, s.Length, sb, s.Length + 8, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (len > 0)
                    return sb.ToString(0, len);
            }
            catch { }
        }

        // Cross-platform character fallback table for macOS & Linux
        var outChars = s.ToCharArray();
        for (int i = 0; i < outChars.Length; i++)
        {
            if (SimpToTradCharMap.TryGetValue(outChars[i], out char tc))
                outChars[i] = tc;
        }
        return new string(outChars);
    }

    private static readonly Dictionary<char, char> SimpToTradCharMap = BuildSimpToTradCharMap();

    private static Dictionary<char, char> BuildSimpToTradCharMap()
    {
        const string simp = "与专业丛东丝丢两严丧个丰临为丽举么义乌乐乔习乡书买乱争于亏云亘亚产亩亲亵亿仅从仑仓仪们价众优伙会伟传伤伦伪伫体余佣佥侠侣侥侦侧侨侩侪侬俣俦俨俩俪俭债倾偬偻偾偿傥傧储傩儿兑兖党兰关兴兹养兽冁内冈册再冒冕冗写军农冢冲决况冻净凄凉凌减凑凛几凤凫凭凯击凼凿刍划刘则刚创删别刬刭刽刿剀剂剐剑剥剧劝办务劢动励劲劳势勋勐勚匀匦匮区医华协单卖卢卤卧卫却卺厂厅历厉压厌厍厕厢厣厦厨厩厮县参叆叇双发变叙叠只台叶号叹叽吁后吓吕吗吨听启吴呒呓呕呖呗员呙呛呜咏咔咙咛咝咤咴咸哌响哑哒哓哔哕哗哙哜哝哟唛唝唠唢唣唤唧啧啬啭啮啰啴啸喷喽喾嗫呵嗳嘘嘤嘱噜嚣团园困囱围囵国图圆圣圹场坂坏块坚坛坜坝坞坟坠垄垅垆垒垦垧垩垫垭垯垱垲垴埘埙埚埝埯堑堕塆墙壮声壳壶处备复够头夸夹夺奁奂奋奖奥妆妇妈妩妪妫姗姜娄娅娆娇娈娱娲娴婳婴婵婶媪嫒嫔嫱嬷孙学孪宁宝实宠审宪宫宽宾寝对寻导寿将尔尘尝尧尴尸尽层屉届属屡屦屿岁岂岖岗岘岙岚岛岩岭岳岽岿峃峄峡峣峤峥峦崂崃崄崭嵘嵚嵛嵝巅巩巯币帅师帏帐帘帜带帧帮帱帻帼幂广庄庆庇床庋序庐庑库应底庖店庙庚府庞废庠庡庢庡腐廉廓廕廖厮厨廛庙厂广干并幸幻幼幽几庁广庄庆库应底店庙府庞废度座庭庳庵庶康庸庹庾廉廊廑廒廓廕廖阙延廷建廿开异弃弄弈弊弋式弑弓引弗弘弛弟张弥弦弧弩弭弯弱弹强归当录彦彻径徕御忆忏忧忾怀态怂怃怄怅怆怜总怼怿恋恳恶恸恹恺恻恼恽悦悫悬悭悯惊惧惨惩惫惬惭惮惯惰想惶惹惺愀愁愈愉意愕愚感愠愣愤愦愧愿慈慊慌慎慑慕慝慢慧慨怂虑慰慵庆慷忧惫憎怜凭憝惮愤憧憨憩悯憬懔懋懑懦惩懒怀悬忏惧慑懿戈戏成我戒戕或战截戮戬户戾房所扁扃扇扈扉手才扎扑扒打扔托扛扣执扩扪扫扬扭扮扯扰扳扶批扼找承技抄抉把抑抒抓投抖抗折抚抛抟抠抡抢护报担拟拢拣拥拦拧拨择挂挚挛挝挞挟挠挡挢挣挤挥挦挨挪挫振挲挹挺挽挟捂捃捅捆捉捋捌捍捎捏捐捕捞损捡换捣捧捩捭据捱捶捷捺捻掀掂掇授掉掊掌掎掏掐排掖掘掠探掣接控推掩措掬掭掮掰掳掴掷掸掺掼掾揄揆揉揍掹描提插揖扬换握揣揩揪揭挥揲援揶揸揽揿搀搁搂搅搋搌搏搐搓搔摇捣搜搞搠搡搦搪搬搭搴携搽摁摄摅摆摇摈摊摒摔摘摞摧摩摭挚抠抟摸摹摺掺撂撄撅撇捞撑撒挠撕撖撙撞撤撩撬播撮撰撵撷撸撺撼擀擂擅操擎擐擒擘擞擢擤擦攀攉攒攘攥攫攮支收攸改攻放政故效敉敌敏救敕敖教敛敝敞敢散敦敬数敲整敷文斋斌斐斑斓斗料斛斜斟斡斤斥斧斩斫断斯新方于施旁旃旄旅旆旋族旒旖旗无既日旦旧旨早旬旭旮旯旰旱时旷旺昀昂昃昆昊昌明昏易昔昕昙昝星映春昧昨昭是昱昴昵昶昼显晁晃晋晌晏晒晓晔晕晖晗晚晟晡晤晦晨普景晰晴晶晷智晾暂暄暇晕晖暌暝暧暨暮暱暴暹暾曙曛曜曝曦曩曰曲更书曹曼曾替最月有朋服朐朔朕朗望朝期朦木未末本札术朱朴朵机朽杀杂权杆杈杉杌李杏材村杓杖杜杞束杠条来杨杩杪杭杯杰杲杳杵杷杼松板极构枇枉枋析枕林枘果枝枞枢枣枥枧枨枪枫枭枯枰枱枳枵架枷枸柁柃柄柏某柑柒染柔柘柙柚柜柝柞柠柢查柩柬柯柰柱柳柴柽柿栀栅标栈栉栊栋栌栎栏树栓栖栗栝校栩株栲栳样核根格栽桀桁桂桃桄桅框案桉桊桌桎桐桑桓桔桕桠桡桢档桤桥桦桧桨桩梦梼梾检棂椁椟椠椤椭椰椴椹椽椿楂楔楗楚楝楞楠楣楦楫楮楯楷楸楹楼概榄榆榇榈榉槛榔榕榘榛榜榧榨榫榭荣榴榷榻槁槊构槌枪槎槐槔槛槟槠槭槲槽槿樊樗樘樟模樨横樯樱樵樽樾橄橇橐橘橙橛橡橥橱橹橼檀檄檎檐檑檗檠檩檫檬欠次欢欣欤欧欲欷欺款歃歆歇歉歌叹止正此步武歧歪歹死歼殁殂殃殄殆殇殉殊残殍殒殓殖殚殛殡殪殳殴段殷杀壳肴毋母每毒比毕毙毛毡毪毫毯毳毵毹毽氅氆氇氍氏氐民氓气氕氖氘氙氚氛氟氡氢氤氦氧氨氩氪氮氯氰氲水永汀汁求汆汇汉汊汐汔汕汗汛汜汝汞江池污汤汨汩汪汰汲汴汶汹汽汾沁沂沃云沅沆沈沉沌沏沐沓沔沙沛沟没沣沤沥沦沧沨沩沪沫沭沮沱沲河沸油治沼沽沾沿泄泅泉泊泌泐泓泔法泖泗泛泞泠泡波泣泥注泪泫泮泯泰泱泳泵泶泷泸泺泻泼泽泾洁洄洇浈浉洋洌洎洒洗洙绛洛洞津洧洪洫洮洱洲洳洵汹浈活洼洽派流浃浅浆浇浈浉浊测浍济浏浐浑浒浓浔浙浚浜浞浠浣浦浩浪浮浯浴海浸浼涂涅消涉涌涎涑涓涔涕涛涝涞涟涠涡涣涤润涧涨涩涪涫涮涯液涵涸涿淀淄淅淆淇淋淌淑淖淘淙泪淞淡淤淦淫淬淮深淳混淹添淼清渊渌渍渎渐渑渔渗渚渝渠渡渣渤渥温渫渭港渰渴游渺湃湄湍湎湓湔湖湘湛湜湟湫湮湾湿溃溅溆溇溉溏源溘溜溟溢溥溦溧溪溯溱溲溴溶溷溺溠溽滁滂滃沧灭滇滋涤滠滑滓滔滕滗滚滞滟滠满滢滤滥滦滨滩滴滹漂漆漉漏漓演漕漠漤漩漪漫漭漯漱漳漶漾潆潇潋潍潘潜潞潟潢潦潭潮潲潴潸潺潼澄澈澉澌澍澎澜澡澧澳澴激浊濂浓澥濑濒濞濠濡涛滥濬濮濯潍滨济濠濡涛滥";
        const string trad = "與專業叢東絲丟兩嚴喪個豐臨為麗舉麼義烏樂喬習鄉書買亂爭於虧雲亙亞產畝親褻億僅從侖倉儀們價眾優夥會偉傳傷倫偽佇體餘傭僉俠侶僥偵側僑儈儕儂俁儔儼倆儷儉債傾傯僂僨償儻儐儲儺兒兌兗黨蘭關興茲養獸囅內岡冊再冒冕冗寫軍農塚沖決況凍淨凄涼凌減湊凜幾鳳鳧憑凱擊氹鑿芻劃劉則剛創刪別剗剄劊劌剴劑剮劍剝劇勸辦務勱動勵勁勞勢勳猛勩勻匭匱區醫華協單賣盧鹵臥衛卻巹廠廳曆厲壓厭厙廁廂厴廈廚廄廝縣參靉靆雙發變敘疊只台葉號嘆嘰籲後嚇呂嗎噸聽啟吳嘸囈嘔嚦唄員咼嗆嗚詠咔嚨嚀噝吒噅咸哌響啞噠嘵嗶噦嘩噲嚌噥喲嘜坰嘮嗩唕喚唧嘖嗇囀嚙囉嘽嘯噴嘍嚳囁呵噯噓嚶囑嚕囂團園困囪圍圇國圖圓聖壙場坂壞塊堅壇壢壩塢墳墜壟壟壚壘墾坰堊墊埡墶壋塏堖塒塤堝埝堷塹墮牆壯聲殼壺處備復夠頭誇夾奪奩奐奮獎奧妝婦媽嫵嫗媯姍姜婁婭嬈嬌孌娛媧嫻嫿嬰嬋嬸媼嬡嬪嬙嬤孫學孿寧寶實寵審憲宮寬賓寢對尋導壽將爾塵嘗堯尷屍盡層屜屆屬屢屨嶼歲豈嶇崗峴岙嵐島岩嶺岳崠巋嶨嶧峽嶢嶠崢巒嶗崍嶮嶄嶸嶔崳嶁巔鞏巰幣帥師幃帳簾幟帶幀幫幬幘幗冪廣莊慶庇床庋序廬廡庫應底庖店廟庚府龐廢庠庡庢庡腐廉廓廕廖廝廚廛廟廠廣干並幸幻幼幽幾廳廣莊慶庫應底店廟府龐廢度座庭庳庵庶康庸庹庾廉廊廑廒廓廕廖闕延廷建廿開異棄弄弈弊弋式弒弓引弗弘弛弟張彌弦弧弩弭彎弱彈強歸當錄彥徹徑徠禦憶懺憂愾懷態慫憮慪悵愴憐總懟懌戀懇惡慟恹愷惻惱惲悅愨懸慳憫驚懼慘懲憊愜慚憚慣惰想惶惹惺愀愁愈愉意愕愚感慍愣憤憒愧願慈慊慌慎懾慕慝慢慧慨慫慮慰慵慶慷憂憊憎憐憑憝憚憤憧憨憩憫憬懍懋懣懦懲懶懷懸懺懼懾懿戈戲成我戒戕或戰截戮戩戶戾房所扁扃扇扈扉手才扎撲扒打扔托扛扣執擴捫掃揚扭扮扯擾扳扶批扼找承技抄抉把抑抒抓投抖抗折撫拋摶摳掄搶護報擔擬攏揀擁攔擰撥擇掛摯攣撾撻挾撓擋撟掙擠揮撏挨挪挫振挲挹挺挽挾捂捃捅捆捉捋捌捍捎捏捐捕撈損撿換搗捧捩捭據捱捶捷捺捻掀掂掇授掉掊掌掎掏掐排掖掘掠探掣接控推掩措掬掭掮掰擄摑擲撣摻摜掾揄揆揉揍掹描提插揖揚換握揣揩揪揭揮揲援揶揸攬撳攙擱摟攪搋搌搏搐搓搔搖搗搜搞搠搡搦搪搬搭搴攜搽摁攝攄擺搖擯攤摒摔摘摞摧摩摭摯摳摶摸摹摺摻撂攖撅撇撈撐撒撓撕撖撙撞撤撩撬播撮撰攆擷擼攛撼擀擂擅操擎擐擒擘擻擢擤擦攀攉攢攘攥攫支收攸改攻放政故效敉敵敏救敕敖教斂敝敞敢散敦敬數敲整敷文齋斌斐斑斕斗料斛斜斟斡斤斥斧斬斫斷斯新方於施旁旃旄旅旆旋族旒旖旗無既日旦舊旨早旬旭旮旯旰旱時曠旺昀昂昃昆昊昌明昏易昔昕曇昝星映春昧昨昭是昱昴昵昶晝顯晁晃晉晌晏曬曉曄暈暉晗晚晟晡晤晦晨普景晰晴晶晷智晾暫暄暇暈暉暌暝曖暨暮暱暴暹暾曙曛曜曝曦曩曰曲更書曹曼曾替最月有朋服朐朔朕朗望朝期朦木未末本札術朱朴朵機朽殺雜權桿杈杉杌李杏材村杓杖杜杞束槓條來楊榪杪杭杯傑杲杳杵杷杼松板極構枇枉枋析枕林枘果枝樅樞棗櫪梘棖槍楓梟枯枰枱枳枵架枷枸柁柃柄柏某柑柒染柔柘柙柚櫃柝柞檸柢查柩柬柯柰柱柳柴檉柿梔柵標棧櫛櫳棟櫨櫟欄樹栓棲栗栝校栩株栲栳樣核根格栽桀桁桂桃桄桅框案桉桊桌桎桐桑桓桔桕椏橈楨檔榿橋樺檜槳樁夢檮梾檢欞槨櫝槧欏橢椰椴椹椽椿楂楔楗楚楝楞楠楣楦楫楮楯楷楸楹樓概欖榆櫬櫚櫸檻榔榕榘榛榜榧榨榫榭榮榴榷榻槁槊構槌槍槎槐槔檻檳槠槭槲槽槿樊樗樘樟模樨橫檣櫻樵樽樾橄橇橐橘橙橛橡櫫櫥櫓櫞檀檄檎檐檑檗檠檁檫檬欠次歡欣歟歐欲欷欺款歃歆歇歉歌嘆止正此步武歧歪歹死殲歿殂殃殄殆殤殉殊殘殍殞殮殖殫殛殯殪殳毆段殷殺殼肴毋母每毒比畢斃毛氈毪毫毯毳毵毹毽氅氆氇氍氏氐民氓氣氕氖氘氙氚氛氟氡氫氤氦氧氨氬氪氮氯氰氳水永汀汁求汆匯漢汊汐汔汕汗汛汜汝汞江池污湯汨汩汪汰汲汴汶洶汽汾沁沂沃雲沅沆沈沉沌沏沐沓沔沙沛溝沒灃漚瀝淪滄渢溈滬沫沭沮沱沲河沸油治沼沽沾沿泄泅泉泊泌泐泓泔法泖泗泛濘泠泡波泣泥注淚泫泮泯泰泱泳泵澩瀧瀘濼瀉潑澤涇潔洄洇湞溮洋洌洎洒洗洙絳洛洞津洧洪洫洮洱洲洳洵洶湞活窪洽派流浹淺漿澆湞溮濁測澮濟瀏滻渾滸濃潯浙浚浜浞浠浣浦浩浪浮浯浴海浸浼塗涅消涉涌涎涑涓涔涕濤澇淶漣溳渦渙滌潤澗漲澀涪涫涮涯液涵涸涿淀淄淅淆淇淋淌淑淖淘淙淚淞淡淤淦淫淬淮深淳混淹添淼清淵淥漬瀆漸澠漁滲渚渝渠渡渣渤渥溫渫渭港渰渴游渺湃湄湍湎湓湔湖湘湛湜湟湫湮灣濕潰濺漵漊溉溏源溘溜溟溢溥溦溧溪溯溱溲溴溶溷溺溠溽滁滂滃滄滅滇滋滌滠滑滓滔滕潷滾滯灩滠滿瀅濾濫灤濱灘滴滹漂漆漉漏漓演漕漠漤漩漪漫漭漯漱漳漶漾瀠瀟灩濰潘潛潞潟潢潦潭潮潲瀦潸潺潼澄澈澉澌澍澎瀾澡澧澳澴激濁濂濃澥瀨瀕濞濠濡濤濫濬濮濯濰濱濟濠濡濤濫";
        var dict = new Dictionary<char, char>(simp.Length + 64);
        int len = Math.Min(simp.Length, trad.Length);
        for (int i = 0; i < len; i++)
        {
            if (simp[i] != trad[i])
                dict[simp[i]] = trad[i];
        }
        // Essential high-frequency UI chars beyond the block above
        foreach (var (s, t) in new (char, char)[]
        {
            ('设', '設'), ('置', '置'), ('语', '語'), ('言', '言'), ('界', '界'), ('面', '面'),
            ('锁', '鎖'), ('释', '釋'), ('检', '檢'), ('查', '查'), ('修', '修'), ('改', '改'),
            ('日', '日'), ('志', '誌'), ('浏', '瀏'), ('览', '覽'), ('器', '器'), ('端', '端'),
            ('钩', '鉤'), ('统', '統'), ('计', '計'), ('诊', '診'), ('断', '斷'), ('复', '複'),
            ('制', '製'), ('贴', '貼'), ('删', '刪'), ('除', '除'), ('编', '編'), ('辑', '輯'),
            ('码', '碼'), ('显', '顯'), ('隐', '隱'), ('藏', '藏'), ('选', '選'), ('择', '擇'),
            ('项', '項'), ('录', '錄'), ('径', '徑'), ('状', '狀'), ('态', '態'), ('细', '細'),
            ('节', '節'), ('详', '詳'), ('情', '情'), ('预', '預'), ('视', '視'), ('窗', '窗'),
            ('口', '口'), ('标', '標'), ('签', '籤'), ('属', '屬'), ('性', '性'), ('值', '值'),
            ('类', '類'), ('型', '型'), ('更', '更'), ('新', '新'), ('还', '還'), ('原', '原'),
            ('突', '突'), ('并', '併'), ('差', '差'), ('异', '異'), ('对', '對'), ('比', '比'),
            ('块', '塊'), ('行', '行'), ('列', '列'), ('页', '頁'), ('条', '條'), ('数', '數'),
            ('据', '據'), ('缓', '緩'), ('存', '存'), ('清', '清'), ('理', '理'), ('重', '重'),
            ('定', '定'), ('位', '位'), ('导', '導'), ('入', '入'), ('出', '出'), ('创', '創'),
            ('建', '建'), ('本', '本'), ('地', '地'), ('远', '遠'), ('服', '服'), ('务', '務'),
            ('户', '戶'), ('密', '密'), ('钥', '鑰'), ('凭', '憑'), ('证', '證'), ('书', '書'),
            ('网', '網'), ('络', '絡'), ('连', '連'), ('接', '接'), ('败', '敗'), ('成', '成'),
            ('功', '功'), ('警', '警'), ('告', '告'), ('错', '錯'), ('误', '誤'), ('确', '確'),
            ('认', '認'), ('取', '取'), ('消', '消'), ('关', '關'), ('闭', '閉'), ('打', '打'),
            ('开', '開'), ('保', '保'), ('左', '左'), ('右', '右'), ('侧', '側'), ('双', '雙'),
            ('单', '單'), ('栏', '欄'), ('缩', '縮'), ('略', '略'), ('图', '圖'), ('谱', '譜'),
            ('节', '節'), ('点', '點'), ('线', '線'), ('颜', '顏'), ('色', '色'), ('主', '主'),
            ('题', '題'), ('深', '深'), ('浅', '淺'), ('跟', '跟'), ('随', '隨'), ('系', '系'),
            ('盘', '盤'), ('监', '監'), ('控', '控'), ('轮', '輪'), ('询', '詢'), ('通', '通'),
            ('知', '知'), ('提', '提'), ('醒', '醒'), ('历', '歷'), ('史', '史'), ('记', '記'),
            ('备', '備'), ('注', '註'), ('说', '說'), ('明', '明'), ('过', '過'), ('滤', '濾'),
            ('匹', '匹'), ('配', '配'), ('全', '全'), ('部', '部'), ('逆', '逆'), ('序', '序'),
            ('暂', '暫'), ('搁', '擱'), ('补', '補'), ('丁', '丁'), ('快', '快'), ('照', '照'),
            ('包', '包'), ('压', '壓'), ('脱', '脫'), ('敏', '敏'), ('撤', '撤'), ('销', '銷'),
            ('跳', '跳'), ('转', '轉'), ('折', '摺'), ('叠', '疊'), ('空', '空'), ('白', '白'),
            ('符', '符'), ('换', '換'), ('动', '動'), ('进', '進'), ('制', '進'), ('摘', '摘'),
            ('要', '要'), ('校', '校'), ('验', '驗'), ('覆', '覆'), ('盖', '蓋'), ('忽', '忽'),
            ('祖', '祖'), ('先', '先'), ('血', '血'), ('缘', '緣'), ('树', '樹'), ('级', '級'),
            ('联', '聯'), ('右', '右'), ('键', '鍵'), ('集', '集'), ('卸', '卸'), ('载', '載')
        })
        {
            dict[s] = t;
        }
        return dict;
    }

    // -------------------------------------------------------------------------
    // en-US (Idiomatic English Translation Engine: Exact + Regex + Phrase)
    // -------------------------------------------------------------------------

    private static string TranslateToEnglish(string body)
    {
        if (ExactEnMap.TryGetValue(body, out var exact))
            return exact;

        foreach (var (rx, evaluator) in PatternEnRules)
        {
            var m = rx.Match(body);
            if (m.Success)
                return evaluator(m);
        }

        // Protect embedded file paths & URLs while translating surrounding UI phrases
        var tokens = new List<string>();
        var s = PathOrUrlTokenRegex.Replace(body, m =>
        {
            string key = $"\uE000{tokens.Count}\uE001";
            tokens.Add(m.Value);
            return key;
        });

        foreach (var (zh, en) in OrderedEnPhrases)
        {
            if (s.Contains(zh, StringComparison.Ordinal))
                s = s.Replace(zh, en, StringComparison.Ordinal);
        }

        for (int i = 0; i < tokens.Count; i++)
            s = s.Replace($"\uE000{i}\uE001", tokens[i], StringComparison.Ordinal);

        return s;
    }

    private static readonly Dictionary<string, string> ExactEnMap = new(StringComparer.Ordinal)
    {
        // Control Center & Preferences
        ["CrossSVN - 控制中心与偏好设置"] = "CrossSVN - Control Center & Preferences",
        ["工作副本与操作台"] = "Working Copies & Actions",
        ["环境自检与右键集成"] = "Environment & Shell Menu",
        ["偏好设置、外部工具与钩子"] = "Preferences, Diff Tools & Hooks",
        ["SVN 命令控制台与诊断"] = "SVN Console & Diagnostics",
        ["已注册监控工作副本（右键条目可快捷执行全部 SVN 操作）："] = "Registered Working Copies (right-click any item for all SVN actions):",
        ["⚡ 挂载系统右键菜单"] = "⚡ Install Context Menu",
        ["+ 注册已有工作副本"] = "+ Add Working Copy",
        ["移除监控记录"] = "Remove Entry",
        ["⬇ 检出新仓库 (Checkout)"] = "⬇ Checkout...",
        ["更新 (Update)"] = "Update",
        ["提交 (Commit)"] = "Commit",
        ["检查修改"] = "Check Modifications",
        ["查看日志"] = "Show Log",
        ["版本浏览器"] = "Repo-Browser",
        ["解决冲突"] = "Resolve",
        ["安全还原"] = "Safe Revert",
        ["深度清理"] = "Clean up",
        ["🔒 获取锁"] = "🔒 Get Lock",
        ["🔓 释放锁"] = "🔓 Release Lock",
        ["🏷️ 属性/Externals"] = "🏷️ Properties / Externals",
        ["🌿 分支/标签/切换"] = "🌿 Branch / Tag / Switch",
        ["🧬 三模式合并向导"] = "🧬 Merge Wizard",
        ["📋 语义剪贴板粘贴"] = "📋 SVN Paste / Move",
        ["📦 搁置与补丁 (Shelve/Patch)"] = "📦 Shelve / Patch",
        ["🔍 版本对比与增量包"] = "🔍 Compare Revisions",
        ["📊 分支演进图谱与统计"] = "📊 Revision Graph & Stats",
        ["🔄 重定位/导入导出/本地建库"] = "🔄 Relocate / Export / Admin",
        ["📡 托盘仓库监控器"] = "📡 Project Monitor",
        ["SVN 可执行程序:"] = "SVN Executable:",
        ["主题跟随:"] = "Theme Mode:",
        ["界面语言:"] = "UI Language:",
        ["后台角标缓存策略:"] = "Status Cache Mode:",
        ["默认开启 Safe Revert（还原/覆盖前先备份至系统废纸篓）"] = "Enable Safe Revert by default (backup overwritten files to Trash before revert)",
        ["开启多仓库窗口专属色标徽章防跨工程误提交 (FR-01-06)"] = "Show multi-repository color badge in window titles & icons (FR-01-06)",
        ["专属代理:"] = "HTTP Proxy:",
        ["HTTP/HTTPS 代理地址 (可选)"] = "HTTP/HTTPS Proxy Host (Optional)",
        ["端口"] = "Port",
        ["外部第三方对比与合并工具配置 (FR-08-03，支持按扩展名绑定与 %base / %mine / %theirs / %merged 占位符)："] = "External Diff & 3-Way Merge Tools (FR-08-03, supports per-extension rules & %base / %mine / %theirs / %merged):",
        ["双击对比 / 解决冲突时优先直接拉起外部第三方工具（取消勾选则统一使用内置 AvaloniaEdit 对比与合并器）"] = "Prefer external third-party tool when opening Diff / Conflict Merge (uncheck to use built-in AvaloniaEdit viewer)",
        ["不使用外部工具 (恢复内置默认对比/合并器)"] = "None (Use Built-in Diff / Merge Viewer)",
        ["选择内置默认或一键套用外部工具模板..."] = "Choose built-in default or external tool preset...",
        ["预置模板:"] = "Preset:",
        ["扩展名:"] = "Ext:",
        ["* 或 .cs"] = "* or .cs",
        ["+ 添加/更新规则"] = "+ Add / Update Rule",
        ["恢复内置默认 (清空外部工具)"] = "Reset to Built-in Default",
        ["Diff 命令:"] = "Diff Cmd:",
        ["Merge 命令:"] = "Merge Cmd:",
        ["Diff 命令模板（留空表示不启用），如: code --diff %base %mine"] = "Diff command template (leave empty to disable), e.g. code --diff %base %mine",
        ["Merge 三方合并模板（留空表示不启用），如: code --wait --merge %mine %theirs %base %merged"] = "3-Way Merge template (leave empty to disable), e.g. code --wait --merge %mine %theirs %base %merged",
        ["浏览程序..."] = "Browse...",
        ["移除"] = "Remove",
        ["跨平台客户端生命周期钩子 (FR-08-02，同时自动兼容仓库 xsvn:*hook / tsvn:*hook 属性)："] = "Client Lifecycle Hooks (FR-08-02, also honors repository xsvn:*hook / tsvn:*hook properties):",
        ["脚本命令，如 python3 %WCROOT%/tools/check.py %PATHS%"] = "Hook command, e.g. python3 %WCROOT%/tools/check.py %PATHS%",
        ["+ 添加客户端钩子"] = "+ Add Client Hook",
        ["仓库安全凭据预存 (macOS Keychain / Windows DPAPI):"] = "Encrypted Credential Vault (macOS Keychain / Windows DPAPI):",
        ["仓库根 URL (如 https://svn.company.com/repo)"] = "Repository Root URL (e.g. https://svn.company.com/repo)",
        ["SVN 用户名"] = "SVN Username",
        ["密码"] = "Password",
        ["加密存入系统钥匙串/DPAPI"] = "Save to OS Vault",
        ["保存偏好配置"] = "Save Preferences",
        ["导出 JSON 配置..."] = "Export JSON Config...",
        ["导入 JSON 配置..."] = "Import JSON Config...",
        ["首次启动环境自检清单 (Onboarding Checklist - FR-09-01)"] = "Environment Self-Check & Shell Integration (FR-09-01)",
        ["重新运行环境自检"] = "Re-run Self-Check",
        ["一键注册当前用户右键菜单 (免管理员)"] = "Install Context Menu (Current User, No Admin Required)",
        ["一键挂载系统文件管理器右键菜单"] = "Install System File Manager Context Menu",
        ["✨ 一键启用文件状态角标 (绿勾/红叹号，需管理员)"] = "✨ Enable File Status Overlays (Admin Required)",
        ["✨ 一键启用文件管理器状态角标与后台守护"] = "✨ Enable File Status Overlays & Daemon",
        ["🤝 交由 TortoiseSVN 显示角标 (防双客户端闪烁)"] = "🤝 Let TortoiseSVN Handle Overlays (Avoid Slot Conflict)",
        ["已切换为 TortoiseSVN 角标"] = "Switched to TortoiseSVN Overlays",
        ["移除状态角标"] = "Remove Overlays",
        ["一键注册当前用户 Windows 资源管理器右键菜单 (免管理员)"] = "Install Windows Explorer Context Menu (Current User, No Admin Required)",
        ["一键挂载系统文件管理器右键菜单 (macOS Quick Actions / Linux Nautilus & Dolphin)"] = "Install System File Manager Context Menu (macOS / Linux)",
        ["卸载右键菜单注册项"] = "Uninstall Context Menu",
        ["🗑️ 彻底卸载 CrossSVN..."] = "🗑️ Uninstall CrossSVN...",
        ["卸载 CrossSVN..."] = "Uninstall CrossSVN...",
        ["偏好设置..."] = "Preferences...",
        ["同时清理个人配置、已存凭据与本地 SQLite 缓存 (~/.crosssvn)"] = "Also delete personal settings, saved credentials, and local SQLite cache (~/.crosssvn)",
        ["确认卸载"] = "Uninstall",
        ["完成并退出"] = "Finish & Quit",
        ["一键清空并重建全部 SQLite 角标与日志缓存"] = "Clear & Rebuild Local SQLite Status / Log Cache",
        ["📦 导出脱敏诊断压缩包 (.zip)..."] = "📦 Export Redacted Diagnostics (.zip)...",
        ["已保存"] = "Saved",
        ["导入成功"] = "Imported",
        ["已成功加载跨平台 JSON 配置。"] = "Cross-platform JSON configuration loaded successfully.",
        ["缓存已重置"] = "Cache Cleared",
        ["本地 SQLite 日志与工作副本状态角标缓存已清空。"] = "Local SQLite log and working copy status caches have been cleared.",
        ["凭据已加密保存"] = "Credentials Saved",
        ["认证信息已安全存入操作系统级凭据保险箱。"] = "Credentials have been encrypted and saved to the OS credential store.",

        // Context Menu & Tray Menu
        ["SVN 检出新仓库 (Checkout)..."] = "SVN Checkout...",
        ["SVN 更新 (Update)"] = "SVN Update",
        ["SVN 提交 (Commit)..."] = "SVN Commit...",
        ["SVN 对比差异 (Diff)..."] = "SVN Diff...",
        ["对比差异 (Diff)"] = "Diff",
        ["对比所选两个文件"] = "Compare Selected 2 Files",
        ["打开三方合并器 (Edit Conflicts)..."] = "Edit Conflicts (3-Way Merge)...",
        ["SVN 搁置暂存与补丁 (Shelve / Patch)..."] = "SVN Shelve / Patch...",
        ["SVN 查看日志 (Show Log)..."] = "SVN Show Log...",
        ["SVN 分支图谱与研发统计 (Revision Graph)..."] = "SVN Revision Graph & Stats...",
        ["SVN 对比版本与热更增量包 (Compare Revisions)..."] = "SVN Compare Revisions...",
        ["SVN 版本浏览器 (Repo-Browser)..."] = "SVN Repo-Browser...",
        ["SVN 解决冲突 (Resolve)..."] = "SVN Resolve...",
        ["SVN 安全还原 (Revert)..."] = "SVN Safe Revert...",
        ["SVN 深度清理 (Clean up)..."] = "SVN Clean up...",
        ["SVN 重定位 / 导入导出 / 本地建库..."] = "SVN Relocate / Export / Admin...",
        ["打开仓库监控器 (Project Monitor)"] = "Open Project Monitor",
        ["立即轮询检查远端新提交"] = "Check for New Commits Now",
        ["打开 CrossSVN 控制中心"] = "Open CrossSVN Control Center",
        ["退出 CrossSVN 托盘常驻"] = "Exit CrossSVN Tray Monitor",
        ["CrossSVN 仓库后台监控器 (点击菜单查看动态)"] = "CrossSVN Project Monitor (Click menu for status)",

        // Common Buttons, Headers & Dialogs
        ["确定"] = "OK",
        ["确定(O)"] = "OK",
        ["取消"] = "Cancel",
        ["关闭"] = "Close",
        ["关闭窗口"] = "Close Window",
        ["知道了"] = "OK",
        ["刷新"] = "Refresh",
        ["刷新变更"] = "Refresh",
        ["重新扫描"] = "Rescan",
        ["全选"] = "Select All",
        ["全不选"] = "Select None",
        ["清空勾选"] = "Clear Selection",
        ["全部(A)"] = "All",
        ["无(N)"] = "None",
        ["无"] = "None",
        ["无版本控制"] = "Unversioned",
        ["已经版本控制"] = "Versioned",
        ["已修改"] = "Modified",
        ["已增加"] = "Added",
        ["已删除"] = "Deleted",
        ["已替换"] = "Replaced",
        ["冲突"] = "Conflicted",
        ["已合并"] = "Merged",
        ["完毕"] = "Completed",
        ["警告!"] = "Warning!",
        ["错误"] = "Error",
        ["提示"] = "Notice",
        ["操作"] = "Action",
        ["动作"] = "Action",
        ["路径"] = "Path",
        ["名称"] = "Name",
        ["版本"] = "Revision",
        ["作者"] = "Author",
        ["日期"] = "Date",
        ["修改日期"] = "Date Modified",
        ["大小"] = "Size",
        ["状态"] = "Status",
        ["属性"] = "Properties",
        ["属性变更"] = "Prop Status",
        ["锁 / 标记"] = "Lock / Tag",
        ["锁定"] = "Lock",
        ["复制来源 / 类型"] = "Copy From / Kind",
        ["相关性"] = "Scope",
        ["信息"] = "Message",
        ["提交备注"] = "Log Message",
        ["提交作者"] = "Author",
        ["准备就绪"] = "Ready",
        ["正在加载..."] = "Loading...",
        ["列表为空"] = "No items",
        ["< 后退(B)"] = "< Back",
        ["下一步(N) >"] = "Next >",

        // DiffMergeWindow & BinaryHexDiffWindow & Table/Image Diff
        ["CrossSVN - 内置双栏差异对比器 (AvaloniaEdit + TextMate Diff)"] = "CrossSVN - Side-by-Side Diff Viewer (AvaloniaEdit + TextMate)",
        ["单栏统一视图"] = "Unified View",
        ["双栏并排视图"] = "Side-by-Side View",
        ["⬆ 上一差异 (Shift+F7)"] = "⬆ Prev Diff (Shift+F7)",
        ["⬇ 下一差异 (F7)"] = "⬇ Next Diff (F7)",
        ["⬆ 上一冲突 (Shift+F8)"] = "⬆ Prev Conflict (Shift+F8)",
        ["⬇ 下一冲突 (F8)"] = "⬇ Next Conflict (F8)",
        ["采用左块 ➔ 右"] = "Use Left ➔ Right",
        ["采用右块 ➔ 左"] = "Use Right ➔ Left",
        ["双侧拼接"] = "Combine Both",
        ["↶ 撤销"] = "↶ Undo",
        ["↷ 重做"] = "↷ Redo",
        ["💾 保存修改 (Ctrl+S)"] = "💾 Save (Ctrl+S)",
        ["外部工具打开"] = "Open in External Tool",
        ["比较全部空白"] = "Compare All Whitespace",
        ["忽略行尾空白"] = "Ignore Trailing Spaces",
        ["忽略空白数量"] = "Ignore Whitespace Changes",
        ["忽略全部空白"] = "Ignore All Whitespace",
        ["忽略大小写"] = "Ignore Case",
        ["仅显示存在差异的行"] = "Only Show Differences",
        ["折叠相同上下文"] = "Collapse Unchanged Context",
        ["显示空白符"] = "Show Whitespace",
        ["自动换行"] = "Word Wrap",
        ["编辑右侧本地文件"] = "Edit Right Working File",
        ["保存生成.bak"] = "Create .bak on Save",
        ["左行:"] = "Left:",
        ["右行:"] = "Right:",
        ["(无对应行)"] = "(Virtual Empty Line)",
        ["两份文件内容一致 (0 处差异)"] = "Files are identical (0 differences)",
        ["Theirs — 远端传入版本"] = "Theirs — Incoming Version",
        ["Mine — 本地工作副本版本"] = "Mine — Local Working Copy",
        ["Merged — 合并输出视图（支持单块采纳与直接微调编辑）"] = "Merged — Output Result (Accept blocks or edit directly)",
        ["采用传入 (Theirs)"] = "Accept Theirs",
        ["采用本地 (Mine)"] = "Accept Mine",
        ["采用基准 (Base)"] = "Accept Base",
        ["先Theirs后Mine"] = "Theirs then Mine",
        ["先Mine后Theirs"] = "Mine then Theirs",
        ["全部冲突采用本地"] = "Accept Mine for All",
        ["全部冲突采用传入"] = "Accept Theirs for All",
        ["✓ 保存并标记冲突已解决 (Ctrl+S)"] = "✓ Save & Mark Resolved (Ctrl+S)",
        ["展开十六进制对比视图 (Hex Diff)"] = "Expand Hex Diff View",
        ["收起十六进制对比视图"] = "Collapse Hex Diff View",
        ["采用左侧版本覆盖本地"] = "Overwrite Local with Left Version",
        ["◀ 上一页 (-1KB)"] = "◀ Prev Page (-1KB)",
        ["下一页 (+1KB) ▶"] = "Next Page (+1KB) ▶",
        ["跳转地址"] = "Go to Offset",
        ["跳转偏移 (如 0x0010 或 256)"] = "Offset (e.g. 0x0010 or 256)",
        ["Little-Endian (小端序)"] = "Little-Endian",
        ["Big-Endian (大端序)"] = "Big-Endian",
        ["数据解释器 (Data Inspector — 选中行首偏移字节实时解码):"] = "Data Inspector (Real-time decoding at selected row offset):",
        ["点击上方任意十六进制行以解析该偏移处的数值类型"] = "Click any hex row above to inspect decoded numeric values at that offset",
        ["对比目标:"] = "Targets:",
        ["文件大小:"] = "File Size:",
        ["修改时间:"] = "Modified:",
        ["体积变化:"] = "Size Delta:",
        ["0 B (大小未变)"] = "0 B (Unchanged)",
        ["(不存在)"] = "(Does not exist)",
        ["(文件末尾 EOF)"] = "(End of File EOF)",
        ["计算中…"] = "Calculating…",
        ["正在后台流式计算摘要…"] = "Streaming checksums in background…",
        ["✓ 二进制内容完全一致 (SHA-256 匹配)"] = "✓ Binary contents are identical (SHA-256 matched)",
        ["≠ 二进制内容存在差异（点击「展开十六进制对比视图」可按字节检视）"] = "≠ Binary contents differ (Click 'Expand Hex Diff View' to inspect bytes)",
        ["支持任意超大文件随机切片读取（零全量内存占用）"] = "Random-access file slicing enabled (zero full-file RAM load)",

        // LogWindow, MergeWizardWindow, MergeLogPickerWindow & ConflictPromptWindow
        ["仅显示影响的路径"] = "Show only affected paths",
        ["仅显示影响的路径(F)"] = "Show only affected paths",
        ["停止在复制/改名(S)"] = "Stop on copy/rename",
        ["隐藏已合并版本"] = "Hide merged revisions",
        ["下 100 条(N)"] = "Next 100",
        ["加载下 100 条"] = "Next 100",
        ["全部显示(A)"] = "Show All",
        ["拉取全部历史"] = "Load All",
        ["提交文件列表"] = "Changed Paths",
        ["● 相关"] = "● Related",
        ["○ 不相关"] = "○ Unrelated",
        ["选择合并类型"] = "Select Merge Type",
        ["合并一个版本范围(R)"] = "Merge a range of revisions",
        ["这个方法适用于你已经在分支(或主干)提交了版本，要合并这些修改到不同分支的场合。"] = "Use this to cherry-pick or sync revisions committed on one branch/trunk into another working copy.",
        ["合并两个不同的树(T)"] = "Merge two different trees",
        ["此方法适用于合并两个分支的差异到工作副本"] = "Use this to merge the differences between two branch/tag URLs into your working copy.",
        ["合并的源 URL(F)"] = "URL to merge from:",
        ["将要合并的修改版本范围"] = "Revision range to merge",
        ["所有版本(R)"] = "all revisions",
        ["指定(a)范围"] = "specific range",
        ["显示日志(L)"] = "Show log...",
        ["显示日志(G)"] = "Show log...",
        ["显示日志(O)"] = "Show log...",
        ["工作副本"] = "Working Copy",
        ["合并选项"] = "Merge Options",
        ["合并深度(D):"] = "Merge depth:",
        ["测试合并(T)"] = "Test merge",
        ["合并(M)"] = "Merge",
        ["全选未合并项"] = "Select All Unmerged",
        ["勾选所选未合并版本 (Space)"] = "Check Selected Unmerged (Space)",
        ["取消勾选所选版本"] = "Uncheck Selected",
        ["Postpone（稍后处理）"] = "Postpone",
        ["Accept base（采用基准版本）"] = "Accept base",
        ["Accept incoming（全部采用传入版本）"] = "Accept incoming",
        ["Reject incoming（拒绝传入修改 / 保留本地版本）"] = "Reject incoming",
        ["Accept incoming for conflicts（仅冲突处采用传入修改）"] = "Accept incoming for conflicts",
        ["Reject conflicts（仅冲突处保留本地修改）"] = "Reject conflicts",
        ["Mark as resolved（标记为已解决）"] = "Mark as resolved",
        ["编辑（编辑文本冲突）"] = "Edit conflicts",
        ["编辑文本冲突"] = "Edit text conflicts",
        ["编辑二进制冲突"] = "Resolve binary conflict",
        ["编辑属性冲突"] = "Resolve property conflict",
        ["编辑目录树冲突"] = "Resolve tree conflict",
        // UnsavedChangesPromptWindow & Folder Property Diff
        ["CrossSVN - 差异对比器"] = "CrossSVN - Diff Viewer",
        ["保存修改。"] = "Save modifications.",
        ["有尚未保存的修改！\n是否要保存你做的修改？"] = "There are unsaved modifications!\nDo you want to save your changes?",
        ["保存"] = "Save",
        ["退出"] = "Exit without saving",
        ["不保存修改并退出差异对比器"] = "Discard modifications and close Diff Viewer",
        ["不要退出差异对比器"] = "Do not close Diff Viewer",
        ["编辑右侧本地属性"] = "Edit Right Working Property",
        ["SVN 属性"] = "SVN Properties",
        ["⚡ 逐项处理冲突..."] = "⚡ Resolve Conflicts Interactively...",
        ["打开冲突解决中心..."] = "Open Conflict Center...",
        ["至少还有一个文件处于冲突状态。"] = "At least one file remains in conflict!",

        // CommitWindow 3-state TortoiseSVN-aligned file context menus
        ["与基础版本比较"] = "Compare with base",
        ["SVN 还原"] = "SVN Revert...",
        ["撤销添加"] = "Undo Add",
        ["导出"] = "Export...",
        ["更新"] = "Update",
        ["显示日志"] = "Show log",
        ["追溯"] = "Blame...",
        ["打开"] = "Open",
        ["打开方式"] = "Open with...",
        ["浏览"] = "Explore to",
        ["删除"] = "Delete",
        ["加入"] = "Add",
        ["增加到忽略列表"] = "Add to ignore list",
        ["获取锁定"] = "Get lock...",
        ["贮藏"] = "Shelve...",
        ["创建补丁"] = "Create patch...",
        ["复制到剪贴板"] = "Copy to clipboard",
        ["编辑冲突"] = "Edit conflicts",
        ["保留本地文件（仅退出版本控制 --keep-local）"] = "Keep local file (--keep-local)"
    };

    private static readonly (Regex Pattern, Func<Match, string> Formatter)[] PatternEnRules =
    [
        (new Regex(@"^修改已保存至(.+)$", RegexOptions.Compiled),
            m => $"Save changes to {m.Groups[1].Value}"),
        (new Regex(@"^(.+) - (.+) : 工作基础版本$", RegexOptions.Compiled),
            m => $"{m.Groups[1].Value} - {m.Groups[2].Value} : Working Base"),
        (new Regex(@"^(.+) - (.+) : 工作副本$", RegexOptions.Compiled),
            m => $"{m.Groups[1].Value} - {m.Groups[2].Value} : Working Copy"),
        (new Regex(@"^(.+) - (.+) : 版本 r(.+)$", RegexOptions.Compiled),
            m => $"{m.Groups[1].Value} - {m.Groups[2].Value} : Revision r{m.Groups[3].Value}"),
        (new Regex(@"^CrossSVN - 差异对比器 - (.+)$", RegexOptions.Compiled),
            m => $"CrossSVN - Diff Viewer - {m.Groups[1].Value}"),
        (new Regex(@"^CrossSVN - 三方冲突合并器 \(Three-Way Merge\) - (.+)$", RegexOptions.Compiled),
            m => $"CrossSVN - Three-Way Merge - {m.Groups[1].Value}"),
        (new Regex(@"^CrossSVN - 统一补丁着色预览器 \(Patch Viewer\) - (.+)$", RegexOptions.Compiled),
            m => $"CrossSVN - Patch Viewer - {m.Groups[1].Value}"),
        (new Regex(@"^CrossSVN - 二进制摘要与十六进制对比器 \(Binary & Hex Diff\) - (.+)$", RegexOptions.Compiled),
            m => $"CrossSVN - Binary & Hex Diff - {m.Groups[1].Value}"),
        (new Regex(@"^CrossSVN - 查看版本日志 \(Show Log\) - (.+)$", RegexOptions.Compiled),
            m => $"CrossSVN - Show Log - {m.Groups[1].Value}"),
        (new Regex(@"^CrossSVN - 冲突解决中心 \(SVN Resolve\) - (.+)$", RegexOptions.Compiled),
            m => $"CrossSVN - Resolve Conflicts - {m.Groups[1].Value}"),
        (new Regex(@"^CrossSVN - 安全还原 \(SVN Revert\) - (.+)$", RegexOptions.Compiled),
            m => $"CrossSVN - Safe Revert - {m.Groups[1].Value}"),
        (new Regex(@"^CrossSVN - 深度清理与恢复 \(Clean up\) - (.+)$", RegexOptions.Compiled),
            m => $"CrossSVN - Clean up - {m.Groups[1].Value}"),
        (new Regex(@"^CrossSVN - 分支、标签与切换中心 \(Branch / Tag / Switch\) - (.+)$", RegexOptions.Compiled),
            m => $"CrossSVN - Branch / Tag / Switch - {m.Groups[1].Value}"),
        (new Regex(@"^CrossSVN - 搁置暂存与补丁管理 \(Shelving & Patch\) - (.+)$", RegexOptions.Compiled),
            m => $"CrossSVN - Shelve & Patch - {m.Groups[1].Value}"),
        (new Regex(@"^CrossSVN - 属性与元数据检视器 \(SVN Inspector & Properties\) - (.+)$", RegexOptions.Compiled),
            m => $"CrossSVN - SVN Properties & Inspector - {m.Groups[1].Value}"),
        (new Regex(@"^CrossSVN - 代码逐行溯源查看器 \(SVN Blame\) - (.+)$", RegexOptions.Compiled),
            m => $"CrossSVN - SVN Blame - {m.Groups[1].Value}"),
        (new Regex(@"^(.+) - 提交 - CrossSVN$", RegexOptions.Compiled),
            m => $"{m.Groups[1].Value} - Commit - CrossSVN"),
        (new Regex(@"^(.+) - 检查修改 - CrossSVN$", RegexOptions.Compiled),
            m => $"{m.Groups[1].Value} - Check Modifications - CrossSVN"),
        (new Regex(@"^(.+) - 版本库浏览器 - CrossSVN$", RegexOptions.Compiled),
            m => $"{m.Groups[1].Value} - Repo-Browser - CrossSVN"),
        (new Regex(@"^合并 - CrossSVN - (.+)$", RegexOptions.Compiled),
            m => $"Merge - CrossSVN - {m.Groups[1].Value}"),
        (new Regex(@"^(.+) - 选择版本范围 - CrossSVN$", RegexOptions.Compiled),
            m => $"{m.Groups[1].Value} - Select Revision Range - CrossSVN"),
        (new Regex(@"^(.+) - 选择版本 - CrossSVN$", RegexOptions.Compiled),
            m => $"{m.Groups[1].Value} - Select Revision - CrossSVN"),
        (new Regex(@"^(.+) \(本地工作副本\)$", RegexOptions.Compiled),
            m => $"{m.Groups[1].Value} (Working Copy)"),
        (new Regex(@"^(.+) \(新增文件 - 无基底\)$", RegexOptions.Compiled),
            m => $"{m.Groups[1].Value} (New File - No Base)"),
        (new Regex(@"^(.+) \(已删除\)$", RegexOptions.Compiled),
            m => $"{m.Groups[1].Value} (Deleted)"),
        (new Regex(@"^(.+) \(此版本前尚不存在\)$", RegexOptions.Compiled),
            m => $"{m.Groups[1].Value} (Did not exist before)"),
        (new Regex(@"^⚡ (\d+) ms 本地直读$", RegexOptions.Compiled),
            m => $"⚡ {m.Groups[1].Value} ms Fast Local"),
        (new Regex(@"^差异块 (\d+) / (\d+) · 新增 (\d+) · 删除 (\d+) · 修改 (\d+) \| 显示 (\d+) / (\d+) 行$", RegexOptions.Compiled),
            m => $"Hunk {m.Groups[1].Value}/{m.Groups[2].Value} · +{m.Groups[3].Value} · -{m.Groups[4].Value} · ~{m.Groups[5].Value} | Showing {m.Groups[6].Value}/{m.Groups[7].Value} lines"),
        (new Regex(@"^两份文件内容一致 \(0 处差异\) · 新增 (\d+) · 删除 (\d+) · 修改 (\d+) \| 显示 (\d+) / (\d+) 行$", RegexOptions.Compiled),
            m => $"Files identical (0 diffs) | Showing {m.Groups[4].Value}/{m.Groups[5].Value} lines"),
        (new Regex(@"^提交文件列表（共 (\d+) 项，全部相关）$", RegexOptions.Compiled),
            m => $"Changed Paths ({m.Groups[1].Value} item(s), all related)"),
        (new Regex(@"^提交文件列表（共 (\d+) 项：相关 (\d+) 项，不相关 (\d+) 项）$", RegexOptions.Compiled),
            m => $"Changed Paths ({m.Groups[1].Value} total: {m.Groups[2].Value} related, {m.Groups[3].Value} unrelated)"),
        (new Regex(@"^提交文件列表（仅显示影响的路径：(\d+) / 共 (\d+) 项）$", RegexOptions.Compiled),
            m => $"Changed Paths (Affected only: {m.Groups[1].Value} / {m.Groups[2].Value})"),
        (new Regex(@"^● 未合并 \[(.+)\]$", RegexOptions.Compiled),
            m => $"● Unmerged [{m.Groups[1].Value}]"),
        (new Regex(@"^✓ 已合并 \[(.+)\]$", RegexOptions.Compiled),
            m => $"✓ Merged [{m.Groups[1].Value}]"),
        (new Regex(@"^○ 分支基线 \[(.+)\]$", RegexOptions.Compiled),
            m => $"○ Pre-branch [{m.Groups[1].Value}]"),
        (new Regex(@"^合并在文件 (.+) 中发现的冲突$", RegexOptions.Compiled),
            m => $"Merge conflict discovered in '{m.Groups[1].Value}'"),
        (new Regex(@"^更新在文件 (.+) 中发现的冲突$", RegexOptions.Compiled),
            m => $"Update conflict discovered in '{m.Groups[1].Value}'"),
        (new Regex(@"^切换分支在文件 (.+) 中发现的冲突$", RegexOptions.Compiled),
            m => $"Switch conflict discovered in '{m.Groups[1].Value}'"),
        (new Regex(@"^(.+) \(递归\)$", RegexOptions.Compiled),
            m => $"{m.Groups[1].Value} (recursively)")
    ];

    private static readonly (string Zh, string En)[] OrderedEnPhrases = BuildOrderedEnPhrases();

    private static (string Zh, string En)[] BuildOrderedEnPhrases()
    {
        var raw = new (string Zh, string En)[]
        {
            ("正在检测本地 SVN 环境与系统扩展集成状态...", "Checking local SVN CLI environment and shell integration..."),
            ("✅ 操作系统平台:", "✅ OS Platform:"),
            ("✅ SVN 命令行内核版本:", "✅ SVN CLI Version:"),
            ("（UTF-8 NFC 自动归一化护航已激活）", " (UTF-8 NFC normalization active)"),
            ("✅ Safe Revert 安全废纸篓备份目录:", "✅ Safe Revert Backup Trash Directory:"),
            ("✅ CLI 弹窗唤醒与构建注入工具已就绪:", "✅ CLI & SubWcRev Tools Ready:"),
            ("ℹ️ 系统文件管理器提示: 点击下方按钮即可为当前用户一键挂载文件夹右键 CrossSVN 级联菜单（无需管理员权限）。",
                "ℹ️ Shell Integration: Click below to register the CrossSVN cascading right-click menu for the current user (no admin rights required)."),
            ("ℹ️ macOS 访达集成提示: 请确认已在「系统设置 -> 通用 -> 登录项与扩展 -> 访达扩展」中启用 CrossSVN Finder Sync 扩展。",
                "ℹ️ macOS Finder Hint: Enable the CrossSVN extension under System Settings -> General -> Login Items & Extensions -> Finder."),
            ("配置已写入 ", "Configuration saved to "),
            ("显示无版本控制的文件(U)", "Show unversioned files"),
            ("显示忽略项", "Show ignored files"),
            ("检查远端仓库", "Check repository"),
            ("提交至:", "Commit to:"),
            ("信息:", "Message:"),
            ("最近信息(R)", "Recent messages"),
            ("选择了 ", "Selected "),
            (" 个文件，共有 ", " of "),
            (" 个文件", " files"),
            ("已显示 ", "Showing "),
            (" 个文件和 ", " files and "),
            (" 文件夹，总共 ", " folders, total "),
            (" 项。", " items."),
            ("正在读取版本库根目录...", "Loading repository root..."),
            ("正在读取远端目录", "Loading remote directory"),
            ("正在读取对比版本…", "Loading revisions for comparison…"),
            ("正在分析三方冲突块…", "Analyzing 3-way merge blocks…"),
            ("当前路径:", "Current URL:"),
            ("双击文件夹进入，双击文件对比改动", "double-click folder to open, file to diff"),
            ("常用仓库书签 (Bookmarks)", "Repository Bookmarks"),
            ("★ 收藏地址", "★ Bookmark"),
            ("⬆ 上一级", "⬆ Up"),
            ("前往", "Go"),
            ("版本(R)", "Rev"),
            ("版本(V)", "Rev"),
            ("检出 (Checkout) - CrossSVN", "Checkout - CrossSVN"),
            ("CrossSVN - 远端版本浏览器 (Repository Browser)", "CrossSVN - Repository Browser"),
            ("CrossSVN - 菜单栏/系统托盘仓库监控器 (Project Monitor)", "CrossSVN - Project Monitor"),
            ("CrossSVN - 结构化配表差异对比器 (.xlsx / .csv / .tsv) - ", "CrossSVN - Spreadsheet Diff (.xlsx / .csv / .tsv) - "),
            ("CrossSVN - 专业图像差异对比器 (Image Diff) - ", "CrossSVN - Image Diff - "),
            ("CrossSVN - 分支演进图谱与研发统计 (Revision Graph & Statistics) - ", "CrossSVN - Revision Graph & Statistics - "),
            ("CrossSVN - 对比两个版本与热更增量包导出 (Compare Revisions) - ", "CrossSVN - Compare Revisions & Patch Export - "),
            ("CrossSVN - 仓库重定位、导入导出与维护工具箱 - ", "CrossSVN - Relocate, Export/Import & Admin - "),
            ("CrossSVN - 获取二进制排他锁 (SVN Get Lock) - ", "CrossSVN - Get Lock - "),
            ("CrossSVN - 释放 / 打破文件锁 (SVN Unlock) - ", "CrossSVN - Release / Break Lock - "),
            ("版本库 URL:", "URL of repository:"),
            ("检出目录:", "Checkout directory:"),
            ("检出深度:", "Checkout depth:"),
            ("选择项目 (Choose Items)...", "Choose items..."),
            ("全部递归 (Infinity)", "Fully recursive"),
            ("完全递归 (Infinity)", "Fully recursive"),
            ("仅直接子节点 (Immediates)", "Immediate children, including folders"),
            ("仅文件子节点 (Files)", "Only file children"),
            ("仅当前层文件 (Files)", "Only file children"),
            ("仅空目录骨架 (Empty)", "Only this item"),
            ("仅此目录自身 (Empty)", "Only this item"),
            ("工作副本深度 (Working copy)", "Working copy"),
            ("最新版本(E)", "HEAD revision"),
            ("最新版本(H)", "HEAD revision"),
            ("过滤 信息、路径、作者、版本号...", "Filter messages, paths, authors, revisions..."),
            ("搜索备注、路径、版本号或单号...", "Search message, path, revision or issue ID..."),
            ("点选上方版本记录查看完整提交备注...", "Select a revision above to view its full commit message..."),
            ("选择上方版本记录查看完整提交备注...", "Select a revision above to view its full commit message..."),
            ("正在执行: ", "Running: "),
            ("成功完成", "Completed successfully"),
            ("共处理 ", "processed "),
            ("耗时 ", "elapsed "),
            ("左 [", "L ["),
            ("右 [", "R ["),
            ("当前切片:", "Slice:"),
            ("总长", "Total"),
            ("虚拟对齐行", "Virtual Line"),
            ("字数:", "Length:"),
            ("输入 @ 或 Ctrl+Space 补全文件名", "Type @ or Ctrl+Space to autocomplete file names"),
            ("工作副本", "Working Copy"),
            ("版本库", "Repository"),
            ("提交", "Commit"),
            ("更新", "Update"),
            ("合并", "Merge"),
            ("检出", "Checkout"),
            ("还原", "Revert"),
            ("清理", "Clean up"),
            ("属性", "Properties"),
            ("日志", "Log"),
            ("对比", "Diff"),
            ("冲突", "Conflict"),
            ("分支", "Branch"),
            ("标签", "Tag"),
            ("切换", "Switch"),
            ("保存", "Save"),
            ("删除", "Delete"),
            ("新增", "Added"),
            ("修改", "Modified")
        };

        return raw.OrderByDescending(x => x.Zh.Length).ToArray();
    }
}
