using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CrossSvn.Core.Ipc;
using Microsoft.Win32;

namespace CrossSvn.Core.Platform;

public sealed record WindowsOverlayEnvironmentReport(
    int TotalSlotCount,
    int CrossSvnSlotCount,
    int TortoiseSlotCount,
    int TortoiseActiveInTop15Count)
{
    public const int WindowsMaxActiveOverlaySlots = 15;
    public const int Windows11EffectiveThirdPartySlots = 11;
    public int CrossSvnActiveInTop11Count { get; init; }
    public bool HasTortoiseOverlays => TortoiseSlotCount > 0;
    public bool BothInstalled => CrossSvnSlotCount > 0 && TortoiseSlotCount > 0;
    public bool ExceedsWindowsSlotLimit => TotalSlotCount > WindowsMaxActiveOverlaySlots;
}

public sealed record LinuxOverlayEnvironmentReport(
    bool HasNautilus,
    bool HasNemo,
    bool HasNautilusScript,
    bool HasNemoScript,
    bool HasNautilusPythonBridge,
    bool HasNemoPythonBridge,
    string PackageManager)
{
    public bool NeedsNautilusBridge => HasNautilus && !HasNautilusPythonBridge;
    public bool NeedsNemoBridge => HasNemo && !HasNemoPythonBridge;
    public bool HasAnyMissingBridge => NeedsNautilusBridge || NeedsNemoBridge;

    public bool IsEffectiveOverlayReady =>
        (HasNautilus && HasNautilusScript && HasNautilusPythonBridge) ||
        (HasNemo && HasNemoScript && HasNemoPythonBridge) ||
        (!HasNautilus && !HasNemo && (HasNautilusScript || HasNemoScript));

    public string BuildSudoInstallCommand()
    {
        bool needNaut = NeedsNautilusBridge || (!HasNautilus && !HasNemo && !HasNautilusPythonBridge);
        bool needNemo = NeedsNemoBridge;
        if (!needNaut && !needNemo)
            return string.Empty;

        var pkgs = GetMissingPackageNames(needNaut, needNemo);
        string pkgArgs = string.Join(" ", pkgs);
        string installPart = PackageManager switch
        {
            "dnf" => $"sudo dnf install -y {pkgArgs}",
            "pacman" => $"sudo pacman -Sy --noconfirm {pkgArgs}",
            "zypper" => $"sudo zypper install -y {pkgArgs}",
            _ => $"sudo apt update && sudo apt install -y {pkgArgs}"
        };

        var reloadParts = new List<string>();
        if (needNaut && HasNautilus) reloadParts.Add("nautilus -q");
        if (needNemo && HasNemo) reloadParts.Add("nemo -q");
        return reloadParts.Count > 0
            ? $"{installPart} && {string.Join(" && ", reloadParts)}"
            : installPart;
    }

    public string BuildElevatedInstallShellScript()
    {
        bool needNaut = NeedsNautilusBridge || (!HasNautilus && !HasNemo && !HasNautilusPythonBridge);
        bool needNemo = NeedsNemoBridge;
        if (!needNaut && !needNemo)
            return string.Empty;

        var pkgs = GetMissingPackageNames(needNaut, needNemo);
        string pkgArgs = string.Join(" ", pkgs);
        return PackageManager switch
        {
            "dnf" => $"dnf install -y {pkgArgs}",
            "pacman" => $"pacman -Sy --noconfirm {pkgArgs}",
            "zypper" => $"zypper install -y {pkgArgs}",
            _ => $"apt-get update && DEBIAN_FRONTEND=noninteractive apt-get install -y {pkgArgs}"
        };
    }

    private List<string> GetMissingPackageNames(bool needNaut, bool needNemo)
    {
        var pkgs = new List<string>(2);
        switch (PackageManager)
        {
            case "dnf":
                if (needNaut) pkgs.Add("nautilus-python");
                if (needNemo) pkgs.Add("nemo-python");
                break;
            case "pacman":
                if (needNaut) pkgs.Add("python-nautilus");
                if (needNemo) pkgs.Add("nemo-python");
                break;
            case "zypper":
                if (needNaut) pkgs.Add("python3-nautilus");
                if (needNemo) pkgs.Add("python3-nemo");
                break;
            default:
                if (needNaut) pkgs.Add("python3-nautilus");
                if (needNemo) pkgs.Add("nemo-python");
                break;
        }
        return pkgs;
    }
}

/// <summary>
/// User-space context menu registrar for Windows Explorer (HKCU top-level Checkout + ExtendedSubCommandsKey cascading menu)
/// and macOS Finder Quick Actions (`~/Library/Services/*.workflow` + `NSServices`) (FR-01-04, FR-09-01).
/// </summary>
public static class ShellIntegrationInstaller
{
    private sealed record ShellMenuDef(string Key, string ZhCn, string ZhTw, string EnUs, string Cmd, string IconFile)
    {
        public string GetTitle(string? lang)
        {
            if (!string.IsNullOrWhiteSpace(lang))
            {
                if (lang.StartsWith("en", StringComparison.OrdinalIgnoreCase)) return EnUs;
                if (lang.Equals("zh-TW", StringComparison.OrdinalIgnoreCase) ||
                    lang.Equals("zh-HK", StringComparison.OrdinalIgnoreCase) ||
                    lang.Contains("Hant", StringComparison.OrdinalIgnoreCase))
                    return ZhTw;
            }
            return ZhCn;
        }
    }

    private static readonly ShellMenuDef[] MenuCommands =
    [
        new("00_checkout", "SVN 检出 (Checkout)...", "SVN 簽出 (Checkout)...", "SVN Checkout...", "checkout", "checkout.ico"),
        new("01_update", "SVN 更新 (Update)", "SVN 更新 (Update)", "SVN Update", "update", "update.ico"),
        new("02_commit", "SVN 提交 (Commit)...", "SVN 提交 (Commit)...", "SVN Commit...", "commit", "commit.ico"),
        new("02a_add", "SVN 添加 (Add)", "SVN 加入版本控制 (Add)", "SVN Add", "add", "commit.ico"),
        new("02b_ignore", "加入忽略列表 (Ignore)...", "加入忽略清單 (Ignore)...", "Add to Ignore List...", "ignore", "properties.ico"),
        new("02c_undoadd", "SVN 撤销添加 (Undo Add)", "SVN 復原加入 (Undo Add)", "SVN Undo Add", "undoadd", "revert.ico"),
        new("03_diff", "SVN 对比差异 (Diff — 多选两文件可直接互比)...", "SVN 對比差異 (Diff — 多選兩檔案可直接互比)...", "SVN Diff (Compare Selected Files)...", "diff", "repostatus.ico"),
        new("03a_diff_left", "设为左侧对比文件 (Select Left for Diff)", "設為左側對比檔案 (Select Left for Diff)", "Select Left File for Diff", "selectdiffleft", "repostatus.ico"),
        new("03b_diff_with_left", "与已选左侧文件对比 (Compare with Left)...", "與已選左側檔案對比 (Compare with Left)...", "Compare with Selected Left File...", "diffwithleft", "repostatus.ico"),
        new("04_log", "SVN 查看日志 (Show Log)...", "SVN 查看日誌 (Show Log)...", "SVN Show Log...", "log", "log.ico"),
        new("05_repobrowser", "SVN 版本浏览器 (Repo-Browser)...", "SVN 儲存庫瀏覽器 (Repo-Browser)...", "SVN Repo-Browser...", "repobrowser", "repobrowser.ico"),
        new("06_checkmods", "SVN 检查修改 (Check Modifications)...", "SVN 檢查修改 (Check Modifications)...", "SVN Check Modifications...", "repostatus", "repostatus.ico"),
        new("07_resolve", "SVN 解决冲突 (Resolve)...", "SVN 解決衝突 (Resolve)...", "SVN Resolve...", "resolve", "resolve.ico"),
        new("08_revert", "SVN 安全还原 (Revert)...", "SVN 安全還原 (Revert)...", "SVN Safe Revert...", "revert", "revert.ico"),
        new("09_cleanup", "SVN 深度清理 (Clean up)...", "SVN 深度清理 (Clean up)...", "SVN Clean up...", "cleanup", "cleanup.ico"),
        new("10_lock", "SVN 获取排他锁 (Get Lock)...", "SVN 取得排他鎖 (Get Lock)...", "SVN Get Lock...", "lock", "lock.ico"),
        new("11_unlock", "SVN 释放锁 (Release Lock)...", "SVN 釋放鎖 (Release Lock)...", "SVN Release Lock...", "unlock", "unlock.ico"),
        new("12_branch", "SVN 分支与标签 (Branch/Tag)...", "SVN 分支與標籤 (Branch/Tag)...", "SVN Branch / Tag...", "branch", "branch.ico"),
        new("13_switch", "SVN 切换分支 (Switch)...", "SVN 切換分支 (Switch)...", "SVN Switch...", "switch", "switch.ico"),
        new("14_merge", "SVN 三模式合并向导 (Merge)...", "SVN 合併精靈 (Merge)...", "SVN Merge...", "merge", "merge.ico"),
        new("15_props", "SVN 属性与元数据检视器 (Properties)...", "SVN 屬性與中繼資料檢視器 (Properties)...", "SVN Properties...", "properties", "properties.ico"),
        new("16_blame", "SVN 代码逐行溯源 (Blame)...", "SVN 程式碼逐行溯源 (Blame)...", "SVN Blame...", "blame", "blame.ico"),
        new("17_shelve", "SVN 搁置 (Shelve)...", "SVN 擱置 (Shelve)...", "SVN Shelve...", "shelve", "shelve.ico"),
        new("17a_unshelve", "SVN 取消搁置 (Unshelve)...", "SVN 取消擱置 (Unshelve)...", "SVN Unshelve...", "unshelve", "unshelve.ico"),
        new("17b_createpatch", "SVN 创建补丁 (Create Patch)...", "SVN 建立修補檔 (Create Patch)...", "SVN Create Patch...", "createpatch", "createpatch.ico"),
        new("17c_applypatch", "SVN 应用补丁 (Apply Patch)...", "SVN 套用修補檔 (Apply Patch)...", "SVN Apply Patch...", "applypatch", "applypatch.ico"),
        new("18_compare", "SVN 对比版本与增量包 (Compare)...", "SVN 對比版本與增量包 (Compare)...", "SVN Compare Revisions...", "comparerevisions", "repostatus.ico"),
        new("19_graph", "SVN 分支演进图谱与统计 (Revision Graph)...", "SVN 分支演進圖譜與統計 (Revision Graph)...", "SVN Revision Graph...", "revisiongraph", "graph.ico"),
        new("20_maint", "SVN 重定位与导入导出 (Maintenance)...", "SVN 重新定位與匯入匯出 (Maintenance)...", "SVN Relocate & Admin...", "maintenance", "relocate.ico"),
        new("21_monitor", "SVN 托盘仓库监控器 (Project Monitor)...", "SVN 系統匣儲存庫監控器 (Project Monitor)...", "SVN Project Monitor...", "monitor", "monitor.ico"),
        new("22_settings", "SVN 设置与控制中心 (Settings)...", "SVN 設定與控制中心 (Settings)...", "SVN Settings...", "settings", "app.ico")
    ];

    private const string WindowsContextMenuClsid = "{9B4F25E1-7C14-4C93-95D0-2E68F3C8A210}";

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    public static bool IsWindowsContextMenuInstalled()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Directory\shellex\ContextMenuHandlers\CrossSVN", writable: false)
                            ?? Registry.CurrentUser.OpenSubKey(@"Software\Classes\Directory\shell\CrossSVN", writable: false);
            return key is not null;
        }
        catch
        {
            return false;
        }
    }

    public static string InstallCurrentUserContextMenu(string? explicitGuiExePath = null, string? language = null, bool startDaemon = true)
    {
        var effectiveLang = language ?? "zh-CN";
        var exePath = explicitGuiExePath ?? Path.Combine(
            AppContext.BaseDirectory,
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "CrossSVN.exe" : "CrossSVN");

        var exeDir = Path.GetDirectoryName(Path.GetFullPath(exePath)) ?? AppContext.BaseDirectory;
        var iconsDir = Path.Combine(exeDir, "Assets", "Icons");
        var appIcoPath = File.Exists(Path.Combine(iconsDir, "app.ico"))
            ? Path.Combine(iconsDir, "app.ico")
            : exePath;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            // Clean up all legacy static verb entries so only the dynamic state-aware COM menu appears
            foreach (var legacyKey in new[]
                     {
                         @"HKCU\Software\Classes\Directory\shell\CrossSVN.Checkout",
                         @"HKCU\Software\Classes\Directory\Background\shell\CrossSVN.Checkout",
                         @"HKCU\Software\Classes\Drive\shell\CrossSVN.Checkout",
                         @"HKCU\Software\Classes\Directory\ContextMenus\CrossSVN",
                         @"HKCU\Software\Classes\Directory\ContextMenus\CrossSVNFiles",
                         @"HKCU\Software\Classes\Directory\shell\CrossSVN",
                         @"HKCU\Software\Classes\Directory\Background\shell\CrossSVN",
                         @"HKCU\Software\Classes\Drive\shell\CrossSVN",
                         @"HKCU\Software\Classes\*\shell\CrossSVN"
                     })
            {
                RunReg($"delete \"{legacyKey}\" /f");
            }

            var dllPath = ResolveWindowsShellOverlayDllPath(exeDir);
            if (!string.IsNullOrEmpty(dllPath) && File.Exists(dllPath))
            {
                // Register user-space HKCU COM server (no Administrator UAC required!) for TortoiseSVN-style dynamic state-aware context menus
                var clsidRoot = $@"HKCU\Software\Classes\CLSID\{WindowsContextMenuClsid}";
                var inprocRoot = $@"{clsidRoot}\InprocServer32";
                RunReg($"add \"{clsidRoot}\" /ve /d \"CrossSVN Dynamic Context Menu\" /f");
                RunReg($"add \"{inprocRoot}\" /ve /d \"{dllPath}\" /f");
                RunReg($"add \"{inprocRoot}\" /v \"ThreadingModel\" /d \"Apartment\" /f");

                // When running elevated (e.g. Administrator account / elevated Explorer with EnableLUA=1),
                // Windows COM ignores HKCU\Software\Classes\CLSID and only resolves HKLM\Software\Classes\CLSID.
                // Mirror the CLSID and Approved entry into HKLM whenever we have Administrator privileges.
                if (IsCurrentProcessElevated())
                {
                    var lmClsidRoot = $@"HKLM\Software\Classes\CLSID\{WindowsContextMenuClsid}";
                    var lmInprocRoot = $@"{lmClsidRoot}\InprocServer32";
                    RunReg($"add \"{lmClsidRoot}\" /ve /d \"CrossSVN Dynamic Context Menu\" /f");
                    RunReg($"add \"{lmInprocRoot}\" /ve /d \"{dllPath}\" /f");
                    RunReg($"add \"{lmInprocRoot}\" /v \"ThreadingModel\" /d \"Apartment\" /f");
                    RunReg($"add \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Shell Extensions\\Approved\" /v \"{WindowsContextMenuClsid}\" /d \"CrossSVN Dynamic Context Menu\" /f");
                }

                foreach (var handlerKey in new[]
                         {
                             @"HKCU\Software\Classes\*\shellex\ContextMenuHandlers\CrossSVN",
                             @"HKCU\Software\Classes\Directory\shellex\ContextMenuHandlers\CrossSVN",
                             @"HKCU\Software\Classes\Directory\Background\shellex\ContextMenuHandlers\CrossSVN",
                             @"HKCU\Software\Classes\Drive\shellex\ContextMenuHandlers\CrossSVN"
                         })
                {
                    RunReg($"add \"{handlerKey}\" /ve /d \"{WindowsContextMenuClsid}\" /f");
                }

                try { SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero); } catch { }
            }
            else
            {
                // Dev-environment fallback when native CrossSvnShellExt.dll has not been compiled yet
                const string dirMenuStore = @"HKCU\Software\Classes\Directory\ContextMenus\CrossSVN";
                const string fileMenuStore = @"HKCU\Software\Classes\Directory\ContextMenus\CrossSVNFiles";
                foreach (var item in MenuCommands)
                {
                    var key = item.Key;
                    var title = item.GetTitle(effectiveLang);
                    var cmd = item.Cmd;
                    var candidateIcon = Path.Combine(iconsDir, item.IconFile);
                    var itemIcon = File.Exists(candidateIcon) ? candidateIcon : appIcoPath;

                    bool fileOnlyCmd = cmd is "selectdiffleft" or "diffwithleft";
                    if (!fileOnlyCmd)
                    {
                        var dirItemKey = $@"{dirMenuStore}\shell\{key}";
                        RunReg($"add \"{dirItemKey}\" /ve /d \"{title}\" /f");
                        RunReg($"add \"{dirItemKey}\" /v \"Icon\" /d \"\\\"{itemIcon}\\\"\" /f");
                        RunReg($"add \"{dirItemKey}\\command\" /ve /d \"\\\"{exePath}\\\" --command {cmd} --path \\\"%V\\.\\\"\" /f");
                    }

                    if (cmd != "checkout")
                    {
                        var fileItemKey = $@"{fileMenuStore}\shell\{key}";
                        RunReg($"add \"{fileItemKey}\" /ve /d \"{title}\" /f");
                        RunReg($"add \"{fileItemKey}\" /v \"Icon\" /d \"\\\"{itemIcon}\\\"\" /f");
                        RunReg($"add \"{fileItemKey}\" /v \"MultiSelectModel\" /d \"Player\" /f");
                        RunReg($"add \"{fileItemKey}\\command\" /ve /d \"\\\"{exePath}\\\" --command {cmd} --path \\\"%1\\\"\" /f");
                    }
                }

                foreach (var (rootTarget, subKeyRef) in new[]
                         {
                             (@"HKCU\Software\Classes\Directory\shell\CrossSVN", @"Directory\ContextMenus\CrossSVN"),
                             (@"HKCU\Software\Classes\Directory\Background\shell\CrossSVN", @"Directory\ContextMenus\CrossSVN"),
                             (@"HKCU\Software\Classes\Drive\shell\CrossSVN", @"Directory\ContextMenus\CrossSVN"),
                             (@"HKCU\Software\Classes\*\shell\CrossSVN", @"Directory\ContextMenus\CrossSVNFiles")
                         })
                {
                    RunReg($"add \"{rootTarget}\" /v \"MUIVerb\" /d \"CrossSVN\" /f");
                    RunReg($"add \"{rootTarget}\" /v \"Icon\" /d \"\\\"{appIcoPath}\\\"\" /f");
                    RunReg($"add \"{rootTarget}\" /v \"MultiSelectModel\" /d \"Player\" /f");
                    RunReg($"add \"{rootTarget}\" /v \"ExtendedSubCommandsKey\" /d \"{subKeyRef}\" /f");
                }
            }

            // Register tsvncmd: and xsvncmd: URI schemes under HKCU (FR-08-04)
            foreach (var scheme in new[] { "tsvncmd", "xsvncmd" })
            {
                var schemeRoot = $@"HKCU\Software\Classes\{scheme}";
                RunReg($"add \"{schemeRoot}\" /ve /d \"URL:CrossSVN Protocol\" /f");
                RunReg($"add \"{schemeRoot}\" /v \"URL Protocol\" /d \"\" /f");
                RunReg($"add \"{schemeRoot}\\shell\\open\\command\" /ve /d \"\\\"{exePath}\\\" \\\"%1\\\"\" /f");
            }

            ConfigureDaemonAutostart(exeDir, enable: true);
            if (startDaemon)
                EnsureBackgroundDaemonRunning(exeDir);

            return $"已成功为当前 Windows 用户挂载智能动态右键菜单「CrossSVN」（按文件/文件夹受控状态自动显示核心操作与子菜单）！\n• 绑定程序：{exePath}";
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            // Purge legacy ~/Library/Services/CrossSVN - *.workflow entries so only native FinderSync (Channel B) remains!
            CleanupMacOsLegacyServicesWorkflows();
            ConfigureDaemonAutostart(exeDir, enable: true);
            if (startDaemon)
                EnsureBackgroundDaemonRunning(exeDir);
            bool appexRegistered = TryRegisterMacOsFinderSyncExtension(exeDir, out var appexPath);
            return appexRegistered
                ? $"已启用 macOS 原生 FinderSync 动态右键菜单与状态角标扩展（已自动清理旧版「服务」菜单冗余项）！\n• 扩展组件：{appexPath}"
                : "已清理旧版「服务」冗余项并配置后台状态守护进程！（注：原生右键与角标扩展 CrossSvnFinderSync.appex 需使用在 macOS 本机构建的发行包）";
        }

        int linuxCount = InstallLinuxFileManagerMenus(exePath, exeDir, effectiveLang);
        InstallLinuxOverlayExtensions(exeDir);
        ConfigureDaemonAutostart(exeDir, enable: true);
        if (startDaemon)
            EnsureBackgroundDaemonRunning(exeDir);
        return $"已在 Linux 自动生成 {linuxCount} 个文件管理器右键菜单项（支持 GNOME Nautilus、Cinnamon Nemo 动态/级联菜单与 KDE Dolphin）及状态角标扩展，并已配置后台守护进程！";
    }

    public static string UninstallCurrentUserContextMenu()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            foreach (var target in new[]
                     {
                         @"HKCU\Software\Classes\*\shellex\ContextMenuHandlers\CrossSVN",
                         @"HKCU\Software\Classes\Directory\shellex\ContextMenuHandlers\CrossSVN",
                         @"HKCU\Software\Classes\Directory\Background\shellex\ContextMenuHandlers\CrossSVN",
                         @"HKCU\Software\Classes\Drive\shellex\ContextMenuHandlers\CrossSVN",
                         $@"HKCU\Software\Classes\CLSID\{WindowsContextMenuClsid}",
                         @"HKCU\Software\Classes\Directory\shell\CrossSVN.Checkout",
                         @"HKCU\Software\Classes\Directory\Background\shell\CrossSVN.Checkout",
                         @"HKCU\Software\Classes\Drive\shell\CrossSVN.Checkout",
                         @"HKCU\Software\Classes\Directory\ContextMenus\CrossSVN",
                         @"HKCU\Software\Classes\Directory\ContextMenus\CrossSVNFiles",
                         @"HKCU\Software\Classes\Directory\shell\CrossSVN",
                         @"HKCU\Software\Classes\Directory\Background\shell\CrossSVN",
                         @"HKCU\Software\Classes\Drive\shell\CrossSVN",
                         @"HKCU\Software\Classes\*\shell\CrossSVN",
                         @"HKCU\Software\Classes\tsvncmd",
                         @"HKCU\Software\Classes\xsvncmd"
                     })
            {
                RunReg($"delete \"{target}\" /f");
            }
            if (IsCurrentProcessElevated())
            {
                RunReg($"delete \"HKLM\\Software\\Classes\\CLSID\\{WindowsContextMenuClsid}\" /f");
                RunReg($"delete \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Shell Extensions\\Approved\" /v \"{WindowsContextMenuClsid}\" /f");
            }
            try { SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero); } catch { }
            return "已从当前用户注册表中完整移除 CrossSVN 动态右键菜单与 URI 协议注册项。";
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            CleanupMacOsLegacyServicesWorkflows();
            try
            {
                Process.Start(new ProcessStartInfo("/usr/bin/pluginkit", "-e ignore -i io.crosssvn.desktop.findersync")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                })?.WaitForExit(2000);
            }
            catch { }
            return "已停用 macOS FinderSync 右键扩展并清理所有遗留工作流项。";
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var nautilusDir = Path.Combine(home, ".local", "share", "nautilus", "scripts", "CrossSVN");
        if (Directory.Exists(nautilusDir))
        {
            try { Directory.Delete(nautilusDir, recursive: true); } catch { }
        }

        // Also clean up any legacy flat CrossSVN-* scripts in ~/.local/share/nautilus/scripts
        var nautilusRoot = Path.Combine(home, ".local", "share", "nautilus", "scripts");
        if (Directory.Exists(nautilusRoot))
        {
            foreach (var f in Directory.EnumerateFiles(nautilusRoot, "CrossSVN-*"))
            {
                try { File.Delete(f); } catch { }
            }
        }

        var dolphinFile = Path.Combine(home, ".local", "share", "kio", "servicemenus", "crosssvn_dolphin.desktop");
        if (File.Exists(dolphinFile))
        {
            try { File.Delete(dolphinFile); } catch { }
        }

        UninstallLinuxNemoMenus(home);

        return "已移除 Linux GNOME Nautilus、Cinnamon Nemo 与 KDE Dolphin 右键菜单项。";
    }

    public static bool IsCurrentProcessElevated()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return string.Equals(Environment.UserName, "root", StringComparison.Ordinal);

        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static WindowsOverlayEnvironmentReport AnalyzeOverlaySubKeyNames(IEnumerable<string> subKeyNames)
    {
        var ordered = subKeyNames
            .Where(static n => !string.IsNullOrEmpty(n))
            .OrderBy(static n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        int crossCount = 0;
        int crossInTop11 = 0;
        int tortoiseCount = 0;
        int tortoiseInTop15 = 0;

        for (int i = 0; i < ordered.Count; i++)
        {
            var name = ordered[i];
            if (name.Contains("CrossSVN", StringComparison.OrdinalIgnoreCase))
            {
                crossCount++;
                if (i < WindowsOverlayEnvironmentReport.Windows11EffectiveThirdPartySlots)
                    crossInTop11++;
            }
            if (name.Contains("Tortoise", StringComparison.OrdinalIgnoreCase))
            {
                tortoiseCount++;
                if (i < WindowsOverlayEnvironmentReport.WindowsMaxActiveOverlaySlots)
                    tortoiseInTop15++;
            }
        }

        return new WindowsOverlayEnvironmentReport(ordered.Count, crossCount, tortoiseCount, tortoiseInTop15)
        {
            CrossSvnActiveInTop11Count = crossInTop11
        };
    }

    public static WindowsOverlayEnvironmentReport InspectWindowsOverlayEnvironment()
    {
        if (!OperatingSystem.IsWindows())
            return new WindowsOverlayEnvironmentReport(0, 0, 0, 0);

        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var overlayRoot = hklm.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\ShellIconOverlayIdentifiers",
                writable: false);
            if (overlayRoot is null)
                return new WindowsOverlayEnvironmentReport(0, 0, 0, 0);

            return AnalyzeOverlaySubKeyNames(overlayRoot.GetSubKeyNames());
        }
        catch
        {
            return new WindowsOverlayEnvironmentReport(0, 0, 0, 0);
        }
    }

    public static bool IsIconOverlayInstalled()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            try
            {
                using var proc = Process.Start(new ProcessStartInfo(
                    "reg.exe",
                    @"query ""HKLM\Software\Microsoft\Windows\CurrentVersion\Explorer\ShellIconOverlayIdentifiers\         1CrossSVN_Conflicted""")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });
                proc?.WaitForExit(1500);
                return proc?.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            if (ResolveMacOsFinderSyncAppexPath(AppContext.BaseDirectory) is null)
                return false;

            try
            {
                using var proc = Process.Start(new ProcessStartInfo("/usr/bin/pluginkit", "-m -i io.crosssvn.desktop.findersync")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });
                var output = proc?.StandardOutput.ReadToEnd() ?? string.Empty;
                proc?.WaitForExit(2000);
                if (output.Contains("io.crosssvn.desktop.findersync", StringComparison.OrdinalIgnoreCase) &&
                    output.Contains("+", StringComparison.Ordinal))
                    return true;
            }
            catch
            {
            }

            return false;
        }

        return InspectLinuxOverlayEnvironment().IsEffectiveOverlayReady;
    }

    public static LinuxOverlayEnvironmentReport InspectLinuxOverlayEnvironment(string? overrideHomeDir = null, IReadOnlyList<string>? overrideLibRoots = null)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux) && overrideHomeDir is null && overrideLibRoots is null)
            return new LinuxOverlayEnvironmentReport(false, false, false, false, false, false, "apt");

        var home = overrideHomeDir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        bool hasNautScript = File.Exists(Path.Combine(home, ".local", "share", "nautilus-python", "extensions", "crosssvn_nautilus.py")) ||
                             File.Exists("/usr/share/nautilus-python/extensions/crosssvn_nautilus.py");
        bool hasNemoScript = File.Exists(Path.Combine(home, ".local", "share", "nemo-python", "extensions", "crosssvn_nemo.py")) ||
                             File.Exists("/usr/share/nemo-python/extensions/crosssvn_nemo.py");

        bool hasNautilus = IsUnixExecutableInPath("nautilus");
        bool hasNemo = IsUnixExecutableInPath("nemo");

        bool hasNautBridge = HasLinuxFileManagerPythonBridge("nautilus", "libnautilus-python.so", overrideLibRoots);
        bool hasNemoBridge = HasLinuxFileManagerPythonBridge("nemo", "libnemo-python.so", overrideLibRoots);

        string pkgMgr = DetectLinuxPackageManager();

        return new LinuxOverlayEnvironmentReport(
            HasNautilus: hasNautilus,
            HasNemo: hasNemo,
            HasNautilusScript: hasNautScript,
            HasNemoScript: hasNemoScript,
            HasNautilusPythonBridge: hasNautBridge,
            HasNemoPythonBridge: hasNemoBridge,
            PackageManager: pkgMgr);
    }

    public static async Task<bool> IsDaemonRespondingAsync()
    {
        var resp = await ShellIpcClient.SendAsync(new IpcEnvelope
        {
            Event = "RequestBadges",
            Params = new IpcRequestParams { Paths = [] }
        }, timeoutMs: 60).ConfigureAwait(false);
        return resp is not null;
    }

    public static void EnsureBackgroundDaemonRunning(string? explicitInstallDir = null)
    {
        try
        {
            // Run IPC probe on thread pool so calling from a UI SynchronizationContext can never deadlock.
            if (Task.Run(IsDaemonRespondingAsync).GetAwaiter().GetResult())
                return;

            var baseDir = !string.IsNullOrWhiteSpace(explicitInstallDir) && Directory.Exists(explicitInstallDir)
                ? Path.GetFullPath(explicitInstallDir)
                : AppContext.BaseDirectory;

            var daemonExe = Path.Combine(
                baseDir,
                RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "xsvn-daemon.exe" : "xsvn-daemon");

            if (!File.Exists(daemonExe))
                return;

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                var psi = new ProcessStartInfo(daemonExe)
                {
                    WorkingDirectory = baseDir,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("--background");
                Process.Start(psi);
                return;
            }

            // On Linux/macOS: fully detach stdio (/dev/null), close inherited FDs > 2, and start a new session
            // via setsid/nohup so parent shells, su, dpkg/apt postinst, pipes, or SSH sessions never hang.
            var escapedDaemon = daemonExe.Replace("'", "'\\''");
            var detachScript =
                "for fd in /proc/$$/fd/*; do " +
                "n=\"${fd##*/}\"; " +
                "case \"$n\" in \"\"|*[!0-9]*) continue ;; esac; " +
                "if [ \"$n\" -gt 2 ]; then eval \"exec ${n}>&-\" 2>/dev/null || true; fi; " +
                "done; " +
                (RuntimeInformation.IsOSPlatform(OSPlatform.Linux)
                    ? $"if command -v setsid >/dev/null 2>&1; then setsid '{escapedDaemon}' --background </dev/null >/dev/null 2>&1 & else nohup '{escapedDaemon}' --background </dev/null >/dev/null 2>&1 & fi"
                    : $"nohup '{escapedDaemon}' --background </dev/null >/dev/null 2>&1 &");

            var unixPsi = new ProcessStartInfo("/bin/sh")
            {
                WorkingDirectory = baseDir,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            unixPsi.ArgumentList.Add("-c");
            unixPsi.ArgumentList.Add(detachScript);
            using var launcher = Process.Start(unixPsi);
            launcher?.WaitForExit(2000);
        }
        catch
        {
        }
    }

    public static void ConfigureDaemonAutostart(string? explicitInstallDir = null, bool enable = true)
    {
        try
        {
            var baseDir = !string.IsNullOrWhiteSpace(explicitInstallDir) && Directory.Exists(explicitInstallDir)
                ? Path.GetFullPath(explicitInstallDir)
                : AppContext.BaseDirectory;

            var daemonExe = Path.Combine(
                baseDir,
                RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "xsvn-daemon.exe" : "xsvn-daemon");

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                const string runKey = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run";
                if (enable && File.Exists(daemonExe))
                    RunReg($"add \"{runKey}\" /v \"CrossSVN.Daemon\" /d \"\\\"{daemonExe}\\\" --background\" /f");
                else if (!enable)
                    RunReg($"delete \"{runKey}\" /v \"CrossSVN.Daemon\" /f");
                return;
            }

            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                var agentsDir = Path.Combine(home, "Library", "LaunchAgents");
                var plistPath = Path.Combine(agentsDir, "io.crosssvn.daemon.plist");
                if (!enable)
                {
                    if (File.Exists(plistPath)) File.Delete(plistPath);
                    return;
                }
                if (!File.Exists(daemonExe)) return;
                Directory.CreateDirectory(agentsDir);
                var escapedDaemonSh = daemonExe.Replace("'", "'\\''");
                var selfHealingMacCmd =
                    $"if [ -x '{escapedDaemonSh}' ]; then exec '{escapedDaemonSh}' --background; " +
                    "else /usr/bin/pluginkit -e ignore -i io.crosssvn.desktop.findersync >/dev/null 2>&1 || true; " +
                    "rm -f \"$HOME/Library/LaunchAgents/io.crosssvn.daemon.plist\" " +
                    "\"$HOME/.local/bin/CrossSVN\" \"$HOME/.local/bin/crosssvn\" \"$HOME/.local/bin/xsvn-gui\" " +
                    "\"$HOME/.local/bin/xsvn-daemon\" \"$HOME/.local/bin/xsubwcrev\" \"$HOME/.local/bin/crosssvn-uninstall\" " +
                    "\"$HOME/.crosssvn/ipc.sock\" \"$HOME/.crosssvn/ipc.port\" 2>/dev/null || true; fi";
                var plist = $"""
                    <?xml version="1.0" encoding="UTF-8"?>
                    <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                    <plist version="1.0">
                    <dict>
                        <key>Label</key>
                        <string>io.crosssvn.daemon</string>
                        <key>ProgramArguments</key>
                        <array>
                            <string>/bin/sh</string>
                            <string>-c</string>
                            <string>{SecurityElement.Escape(selfHealingMacCmd)}</string>
                        </array>
                        <key>RunAtLoad</key>
                        <true/>
                        <key>KeepAlive</key>
                        <false/>
                    </dict>
                    </plist>
                    """.Replace("\r\n", "\n");
                File.WriteAllText(plistPath, plist, new UTF8Encoding(false));
                return;
            }

            var autostartDir = Path.Combine(home, ".config", "autostart");
            var desktopFile = Path.Combine(autostartDir, "crosssvn-daemon.desktop");
            if (!enable)
            {
                if (File.Exists(desktopFile)) File.Delete(desktopFile);
                return;
            }
            if (!File.Exists(daemonExe)) return;
            Directory.CreateDirectory(autostartDir);
            var escapedLinuxDaemon = daemonExe.Replace("'", "'\\''");
            var content = $"""
                [Desktop Entry]
                Type=Application
                Name=CrossSVN Cache Daemon
                Comment=Background SVN Working Copy Status Badge Daemon
                Exec=/bin/sh -c "if [ -x '{escapedLinuxDaemon}' ]; then exec '{escapedLinuxDaemon}' --background; else rm -f \"$HOME/.config/autostart/crosssvn-daemon.desktop\"; fi"
                Terminal=false
                Hidden=false
                X-GNOME-Autostart-enabled=true
                """.Replace("\r\n", "\n");
            File.WriteAllText(desktopFile, content, new UTF8Encoding(false));
        }
        catch
        {
        }
    }

    public static bool IsUnixInstallRemovedOrTrashed(
        string startupDaemonExePath,
        string? overrideHomeDir = null,
        bool? simulateMacPlatform = null)
    {
        if (string.IsNullOrWhiteSpace(startupDaemonExePath))
            return false;

        var norm = startupDaemonExePath.Replace('\\', '/');
        if (norm.Contains("/.Trash/", StringComparison.OrdinalIgnoreCase) ||
            norm.Contains("/.local/share/Trash/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (File.Exists(startupDaemonExePath))
            return false;

        bool isMac = simulateMacPlatform ?? RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
        if (isMac)
        {
            var home = overrideHomeDir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            // If user moved CrossSVN.app from ~/Downloads into /Applications or ~/Applications, keep running!
            if (File.Exists("/Applications/CrossSVN.app/Contents/MacOS/xsvn-daemon") ||
                File.Exists(Path.Combine(home, "Applications", "CrossSVN.app", "Contents", "MacOS", "xsvn-daemon")))
            {
                return false;
            }
        }

        return true;
    }

    public static void CleanupOrphanedUnixUserArtifacts(string? overrideHomeDir = null)
    {
        try
        {
            var home = overrideHomeDir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (overrideHomeDir is null)
            {
                UninstallCurrentUserContextMenu();
                UninstallIconOverlays(allowElevationPrompt: false);
            }

            foreach (var staleFile in new[]
                     {
                         Path.Combine(home, "Library", "LaunchAgents", "io.crosssvn.daemon.plist"),
                         Path.Combine(home, ".config", "autostart", "crosssvn-daemon.desktop"),
                         Path.Combine(home, ".local", "share", "applications", "crosssvn.desktop"),
                         Path.Combine(home, ".crosssvn", "ipc.sock"),
                         Path.Combine(home, ".crosssvn", "ipc.port")
                     })
            {
                try { if (File.Exists(staleFile)) File.Delete(staleFile); } catch { }
            }

            var localBin = Path.Combine(home, ".local", "bin");
            if (Directory.Exists(localBin))
            {
                foreach (var linkName in new[] { "CrossSVN", "crosssvn", "xsvn-gui", "xsvn-daemon", "xsubwcrev", "crosssvn-uninstall" })
                {
                    try
                    {
                        var p = Path.Combine(localBin, linkName);
                        var fi = new FileInfo(p);
                        if (fi.LinkTarget is not null && !File.Exists(p))
                            fi.Delete();
                    }
                    catch { }
                }
            }
        }
        catch
        {
        }
    }

    public static string InstallIconOverlays(
        string? explicitInstallDir = null,
        bool allowElevationPrompt = false,
        bool restartExplorer = false,
        bool startDaemon = true)
    {
        var baseDir = !string.IsNullOrWhiteSpace(explicitInstallDir) && Directory.Exists(explicitInstallDir)
            ? Path.GetFullPath(explicitInstallDir)
            : AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var dllPath = ResolveWindowsShellOverlayDllPath(baseDir);
            if (dllPath is null || !File.Exists(dllPath))
                return $"未找到原生角标扩展组件 CrossSvnShellExt.dll（搜索目录：{baseDir}）。请使用完整发行包或运行 publish-all.ps1 编译该组件。";

            var dllDir = Path.GetDirectoryName(dllPath) ?? baseDir;
            ConfigureDaemonAutostart(dllDir, enable: true);

            if (!IsCurrentProcessElevated())
            {
                if (!allowElevationPrompt)
                    return "注册 Windows 资源管理器状态角标需要管理员权限（写入 HKLM ShellIconOverlayIdentifiers）。";

                var daemonExe = Path.Combine(dllDir, "xsvn-daemon.exe");
                bool elevatedOk = false;
                if (File.Exists(daemonExe))
                {
                    try
                    {
                        var args = $"--install-overlays \"{dllDir}\"" + (restartExplorer ? " --restart-explorer" : "");
                        using var p = Process.Start(new ProcessStartInfo(daemonExe, args)
                        {
                            UseShellExecute = true,
                            Verb = "runas"
                        });
                        p?.WaitForExit(15000);
                        elevatedOk = p?.ExitCode == 0 && IsIconOverlayInstalled();
                    }
                    catch
                    {
                        return "已取消管理员授权，文件状态角标未注册。";
                    }
                }
                else
                {
                    try
                    {
                        using var p = Process.Start(new ProcessStartInfo("regsvr32.exe", $"/s \"{dllPath}\"")
                        {
                            UseShellExecute = true,
                            Verb = "runas"
                        });
                        p?.WaitForExit(10000);
                        elevatedOk = p?.ExitCode == 0 && IsIconOverlayInstalled();
                        if (elevatedOk && restartExplorer)
                            RestartWindowsExplorerGracefully();
                    }
                    catch
                    {
                        return "已取消管理员授权，文件状态角标未注册。";
                    }
                }

                if (startDaemon)
                    EnsureBackgroundDaemonRunning(dllDir);
                return elevatedOk
                    ? "已成功注册 Windows 6 级文件状态角标（绿勾/红叹号/冲突/新增/删除/锁定），并已启动后台缓存守护进程与刷新资源管理器！"
                    : "角标注册未完成，请确认已通过管理员 UAC 授权。";
            }

            // Already running as Administrator: register COM DLL directly
            using (var regProc = Process.Start(new ProcessStartInfo("regsvr32.exe", $"/s \"{dllPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            }))
            {
                regProc?.WaitForExit(8000);
                if (regProc?.ExitCode != 0)
                    return $"regsvr32 注册 CrossSvnShellExt.dll 失败（退出码 {regProc?.ExitCode}）。";
            }

            if (restartExplorer)
                RestartWindowsExplorerGracefully();

            if (startDaemon)
                EnsureBackgroundDaemonRunning(dllDir);
            return "已成功注册 Windows 6 级文件状态角标并启动后台缓存守护进程！";
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            ConfigureDaemonAutostart(baseDir, enable: true);
            if (startDaemon)
                EnsureBackgroundDaemonRunning(baseDir);

            if (TryRegisterMacOsFinderSyncExtension(baseDir, out var appexPath))
            {
                return $"已注册并启用 macOS FinderSync 状态角标扩展（{appexPath}）及后台状态守护进程！\n如访达未立即显示角标，可在「系统设置 -> 通用 -> 登录项与扩展 -> 访达」中确认勾选 CrossSVN 扩展，或重启访达（killall Finder）。";
            }
            return "已配置 macOS 后台状态守护进程（注：未在当前应用包内找到 CrossSvnFinderSync.appex，请在 macOS 上重新运行 publish-all.ps1 或 pack-macos-app.sh 编译嵌入）。";
        }

        InstallLinuxOverlayExtensions(baseDir);
        ConfigureDaemonAutostart(baseDir, enable: true);
        if (startDaemon)
            EnsureBackgroundDaemonRunning(baseDir);

        var linuxEnv = InspectLinuxOverlayEnvironment();
        bool installedBridgeNow = false;
        if (linuxEnv.HasAnyMissingBridge && allowElevationPrompt)
        {
            installedBridgeNow = TryInstallLinuxPythonBridgesElevated(linuxEnv);
            linuxEnv = InspectLinuxOverlayEnvironment();
        }

        if (restartExplorer || installedBridgeNow)
            ReloadLinuxFileManagersGracefully(linuxEnv);

        if (!linuxEnv.HasAnyMissingBridge)
        {
            return "已成功启用 Linux 文件管理器状态角标扩展并启动后台缓存守护进程！（打开受控工作副本目录即可查看实时 SVN 状态角标）";
        }

        var sudoCmd = linuxEnv.BuildSudoInstallCommand();
        return $"已部署 Linux 状态角标插件并启动后台守护进程！\n\n检测到系统尚未安装文件管理器 Python 桥接库，请在终端执行以下命令完成安装（需 sudo 管理员权限）：\n{sudoCmd}";
    }

    public static string UninstallIconOverlays(
        string? explicitInstallDir = null,
        bool allowElevationPrompt = false,
        bool restartExplorer = false)
    {
        var baseDir = !string.IsNullOrWhiteSpace(explicitInstallDir) && Directory.Exists(explicitInstallDir)
            ? Path.GetFullPath(explicitInstallDir)
            : AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        ConfigureDaemonAutostart(baseDir, enable: false);

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var dllPath = ResolveWindowsShellOverlayDllPath(baseDir);
            if (!IsCurrentProcessElevated())
            {
                if (!allowElevationPrompt)
                    return "移除 Windows 系统状态角标注册项需要管理员权限。";

                var daemonExe = Path.Combine(baseDir, "xsvn-daemon.exe");
                try
                {
                    if (File.Exists(daemonExe))
                    {
                        var args = $"--uninstall-overlays \"{baseDir}\"" + (restartExplorer ? " --restart-explorer" : "");
                        using var p = Process.Start(new ProcessStartInfo(daemonExe, args)
                        {
                            UseShellExecute = true,
                            Verb = "runas"
                        });
                        p?.WaitForExit(15000);
                    }
                    else if (dllPath is not null && File.Exists(dllPath))
                    {
                        using var p = Process.Start(new ProcessStartInfo("regsvr32.exe", $"/u /s \"{dllPath}\"")
                        {
                            UseShellExecute = true,
                            Verb = "runas"
                        });
                        p?.WaitForExit(10000);
                        if (restartExplorer)
                            RestartWindowsExplorerGracefully();
                    }
                }
                catch
                {
                    return "已取消管理员授权。";
                }
                return restartExplorer
                    ? "已移除 CrossSVN 状态角标注册项并刷新资源管理器（系统角标槽位已释放，TortoiseSVN 等工具角标可完整恢复显示）。"
                    : "已移除 Windows 资源管理器文件状态角标注册项。";
            }

            if (dllPath is not null && File.Exists(dllPath))
            {
                using var p = Process.Start(new ProcessStartInfo("regsvr32.exe", $"/u /s \"{dllPath}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                p?.WaitForExit(6000);
            }
            else
            {
                // Fallback registry cleanup if DLL was already deleted
                foreach (var prefix in new[] { "         ", "   " })
                {
                    foreach (var suffix in new[]
                             {
                                 "1CrossSVN_Conflicted",
                                 "2CrossSVN_Modified",
                                 "3CrossSVN_Added",
                                 "4CrossSVN_Deleted",
                                 "5CrossSVN_Locked",
                                 "6CrossSVN_Normal"
                             })
                    {
                        RunReg($@"delete ""HKLM\Software\Microsoft\Windows\CurrentVersion\Explorer\ShellIconOverlayIdentifiers\{prefix}{suffix}"" /f");
                    }
                }
                for (int i = 1; i <= 6; i++)
                    RunReg($@"delete ""HKLM\Software\Classes\CLSID\{{9B4F25E1-7C14-4C93-95D0-2E68F3C8A20{i}}}"" /f");
            }

            if (restartExplorer)
                RestartWindowsExplorerGracefully();

            return restartExplorer
                ? "已移除 CrossSVN 状态角标注册项并刷新资源管理器。"
                : "已移除 Windows 资源管理器文件状态角标注册项。";
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            try
            {
                Process.Start(new ProcessStartInfo("/usr/bin/pluginkit", "-e ignore -i io.crosssvn.desktop.findersync")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                })?.WaitForExit(2000);
            }
            catch { }
            return "已停用 macOS FinderSync 状态角标扩展与后台自启项。";
        }

        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (var pyExt in new[]
                     {
                         Path.Combine(home, ".local", "share", "nautilus-python", "extensions", "crosssvn_nautilus.py"),
                         Path.Combine(home, ".local", "share", "nemo-python", "extensions", "crosssvn_nemo.py")
                     })
            {
                if (File.Exists(pyExt))
                {
                    try { File.Delete(pyExt); } catch { }
                }
            }
        }
        return "已移除状态角标扩展与后台自启项。";
    }

    private static string? ResolveMacOsFinderSyncAppexPath(string? baseDir)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(baseDir))
        {
            var appFromBase = Path.GetFullPath(Path.Combine(baseDir, "..", ".."));
            candidates.Add(Path.Combine(appFromBase, "Contents", "PlugIns", "CrossSvnFinderSync.appex"));
        }
        candidates.Add("/Applications/CrossSVN.app/Contents/PlugIns/CrossSvnFinderSync.appex");
        candidates.Add(Path.Combine(home, "Applications", "CrossSVN.app", "Contents", "PlugIns", "CrossSvnFinderSync.appex"));

        foreach (var c in candidates)
        {
            if (Directory.Exists(c))
                return c;
        }
        return null;
    }

    private static bool TryRegisterMacOsFinderSyncExtension(string? baseDir, out string appexPath)
    {
        appexPath = ResolveMacOsFinderSyncAppexPath(baseDir) ?? string.Empty;
        if (string.IsNullOrEmpty(appexPath))
            return false;

        try
        {
            var appBundle = Path.GetFullPath(Path.Combine(appexPath, "..", "..", ".."));
            const string lsregister = "/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister";
            if (File.Exists(lsregister))
            {
                using var lsProc = Process.Start(new ProcessStartInfo(lsregister, $"-f \"{appBundle}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                lsProc?.WaitForExit(4000);
            }

            using (var addProc = Process.Start(new ProcessStartInfo("/usr/bin/pluginkit", $"-a \"{appexPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            }))
            {
                addProc?.WaitForExit(3000);
            }

            using (var enableProc = Process.Start(new ProcessStartInfo("/usr/bin/pluginkit", "-e use -i io.crosssvn.desktop.findersync")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            }))
            {
                enableProc?.WaitForExit(3000);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? ResolveWindowsShellOverlayDllPath(string baseDir)
    {
        var direct = Path.Combine(baseDir, "CrossSvnShellExt.dll");
        if (File.Exists(direct)) return direct;

        // Dev build fallback: check repo native/windows/CrossSvnExplorerExt/bin/x64/CrossSvnShellExt.dll
        var probe = baseDir;
        for (int i = 0; i < 6 && !string.IsNullOrEmpty(probe); i++)
        {
            var candidate = Path.Combine(probe, "native", "windows", "CrossSvnExplorerExt", "bin", "x64", "CrossSvnShellExt.dll");
            if (File.Exists(candidate)) return candidate;
            probe = Path.GetDirectoryName(probe);
        }
        return null;
    }

    private static void InstallLinuxOverlayExtensions(string baseDir)
    {
        InstallSingleLinuxPythonExtension(baseDir, "crosssvn_nautilus.py", "nautilus-python");
        InstallSingleLinuxPythonExtension(baseDir, "crosssvn_nemo.py", "nemo-python");
    }

    private static bool HasLinuxFileManagerPythonBridge(string fmSubDirName, string bridgeSoFileName, IReadOnlyList<string>? overrideLibRoots = null)
    {
        var libRoots = overrideLibRoots ?? ["/usr/lib", "/usr/lib64", "/usr/local/lib", "/lib"];
        foreach (var root in libRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                continue;

            if (ProbeExtensionDirsUnder(Path.Combine(root, fmSubDirName), bridgeSoFileName))
                return true;

            try
            {
                foreach (var archDir in Directory.EnumerateDirectories(root))
                {
                    if (ProbeExtensionDirsUnder(Path.Combine(archDir, fmSubDirName), bridgeSoFileName))
                        return true;
                }
            }
            catch
            {
            }
        }
        return false;

        static bool ProbeExtensionDirsUnder(string fmRootDir, string soName)
        {
            if (!Directory.Exists(fmRootDir))
                return false;
            try
            {
                foreach (var extDir in Directory.EnumerateDirectories(fmRootDir, "extensions*"))
                {
                    if (File.Exists(Path.Combine(extDir, soName)))
                        return true;
                }
            }
            catch
            {
            }
            return false;
        }
    }

    private static bool IsUnixExecutableInPath(string binaryName)
    {
        foreach (var stdDir in new[] { "/usr/bin", "/usr/local/bin", "/bin" })
        {
            if (File.Exists(Path.Combine(stdDir, binaryName)))
                return true;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                if (File.Exists(Path.Combine(dir, binaryName)))
                    return true;
            }
            catch { }
        }
        return false;
    }

    private static string DetectLinuxPackageManager()
    {
        if (IsUnixExecutableInPath("apt-get") || IsUnixExecutableInPath("apt")) return "apt";
        if (IsUnixExecutableInPath("dnf")) return "dnf";
        if (IsUnixExecutableInPath("pacman")) return "pacman";
        if (IsUnixExecutableInPath("zypper")) return "zypper";
        return "apt";
    }

    private static bool TryInstallLinuxPythonBridgesElevated(LinuxOverlayEnvironmentReport env)
    {
        var installScript = env.BuildElevatedInstallShellScript();
        if (string.IsNullOrWhiteSpace(installScript))
            return false;

        try
        {
            ProcessStartInfo psi;
            if (IsCurrentProcessElevated())
            {
                psi = new ProcessStartInfo("/bin/sh")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(installScript);
            }
            else
            {
                bool hasDisplay = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")) ||
                                  !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
                if (!hasDisplay || !IsUnixExecutableInPath("pkexec"))
                    return false;

                psi = new ProcessStartInfo("pkexec")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("/bin/sh");
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(installScript);
            }

            using var proc = Process.Start(psi);
            if (proc is null)
                return false;
            proc.WaitForExit(180_000);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static void ReloadLinuxFileManagersGracefully(LinuxOverlayEnvironmentReport env)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return;

        if (env.HasNautilus && env.HasNautilusPythonBridge)
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo("nautilus", "-q")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });
                p?.WaitForExit(3000);
            }
            catch { }
        }

        if (env.HasNemo && env.HasNemoPythonBridge)
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo("nemo", "-q")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });
                p?.WaitForExit(3000);
            }
            catch { }
        }
    }

    private static void InstallSingleLinuxPythonExtension(string baseDir, string scriptFileName, string extensionHostDirName)
    {
        try
        {
            var srcPy = Path.Combine(baseDir, scriptFileName);
            if (!File.Exists(srcPy))
            {
                var probe = baseDir;
                for (int i = 0; i < 6 && !string.IsNullOrEmpty(probe); i++)
                {
                    var candidate = Path.Combine(probe, "native", "linux", scriptFileName);
                    if (File.Exists(candidate)) { srcPy = candidate; break; }
                    probe = Path.GetDirectoryName(probe);
                }
            }
            if (!File.Exists(srcPy)) return;

            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var extDir = Path.Combine(home, ".local", "share", extensionHostDirName, "extensions");
            var dstPy = Path.Combine(extDir, scriptFileName);
            var systemPy = Path.Combine("/usr/share", extensionHostDirName, "extensions", scriptFileName);
            if (File.Exists(systemPy))
            {
                // Avoid duplicate extension loading when system .deb already provides it under /usr/share
                if (File.Exists(dstPy))
                {
                    try { File.Delete(dstPy); } catch { }
                }
                return;
            }

            Directory.CreateDirectory(extDir);
            File.Copy(srcPy, dstPy, overwrite: true);
        }
        catch
        {
        }
    }

    private static void RestartWindowsExplorerGracefully()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
        try
        {
            foreach (var exp in Process.GetProcessesByName("explorer"))
            {
                using (exp)
                {
                    try
                    {
                        exp.Kill();
                        exp.WaitForExit(3000);
                    }
                    catch { }
                }
            }
            Thread.Sleep(350);
            Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true });
            Thread.Sleep(800);
            try { SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero); } catch { }
            try
            {
                using var ie4 = Process.Start(new ProcessStartInfo("ie4uinit.exe", "-show")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
                ie4?.WaitForExit(3000);
            }
            catch { }
        }
        catch
        {
        }
    }

    private static void CleanupMacOsLegacyServicesWorkflows()
    {
        try
        {
            var servicesDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Services");
            if (!Directory.Exists(servicesDir))
                return;

            bool removedAny = false;
            foreach (var staleDir in Directory.EnumerateDirectories(servicesDir, "CrossSVN - *.workflow"))
            {
                try
                {
                    Directory.Delete(staleDir, recursive: true);
                    removedAny = true;
                }
                catch { }
            }

            if (removedAny)
            {
                Process.Start(new ProcessStartInfo("/System/Library/CoreServices/pbs", "-flush")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                })?.WaitForExit(1500);
                Process.Start(new ProcessStartInfo("/System/Library/CoreServices/pbs", "-update")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                })?.WaitForExit(1500);
            }
        }
        catch
        {
        }
    }

    private static int InstallLinuxFileManagerMenus(string exePath, string exeDir, string language)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var utf8NoBom = new UTF8Encoding(false);

        // Ensure `crosssvn` theme icon is discoverable in user-space too (for .run / portable installs)
        TryInstallLinuxUserIcon(home, exeDir);

        var nautilusDir = Path.Combine(home, ".local", "share", "nautilus", "scripts", "CrossSVN");
        if (Directory.Exists(nautilusDir))
        {
            try { Directory.Delete(nautilusDir, recursive: true); } catch { }
        }
        Directory.CreateDirectory(nautilusDir);

        int count = 0;
        var actionsList = new List<string>();
        var dolphinBody = new StringBuilder();
        var escapedExe = exePath.Replace("'", "'\\''");

        foreach (var item in MenuCommands)
        {
            var key = item.Key;
            var title = item.GetTitle(language);
            var cmd = item.Cmd;
            var scriptPath = Path.Combine(nautilusDir, title.Replace("/", "-"));
            var shContent =
                "#!/usr/bin/env bash\n" +
                "JOINED=\"\"\n" +
                "if [ -n \"${NAUTILUS_SCRIPT_SELECTED_FILE_PATHS:-}\" ]; then\n" +
                "  while IFS= read -r line; do\n" +
                "    [ -z \"$line\" ] && continue\n" +
                "    if [ -z \"$JOINED\" ]; then JOINED=\"$line\"; else JOINED=\"${JOINED}*${line}\"; fi\n" +
                "  done <<< \"$NAUTILUS_SCRIPT_SELECTED_FILE_PATHS\"\n" +
                "fi\n" +
                "if [ -z \"$JOINED\" ]; then JOINED=\"$PWD\"; fi\n" +
                $"nohup '{escapedExe}' --command {cmd} --path \"$JOINED\" </dev/null >/dev/null 2>&1 &\n";
            File.WriteAllText(scriptPath, shContent, utf8NoBom);
            SetUnixExecutableModeSafe(scriptPath);

            actionsList.Add(key);
            dolphinBody.AppendLine($"[Desktop Action {key}]");
            dolphinBody.AppendLine($"Name={title}");
            dolphinBody.AppendLine($"Icon=crosssvn");
            dolphinBody.AppendLine($"Exec=\"{exePath}\" --command {cmd} --path %u");
            dolphinBody.AppendLine();
            count++;
        }

        var dolphinDir = Path.Combine(home, ".local", "share", "kio", "servicemenus");
        Directory.CreateDirectory(dolphinDir);
        var desktopContent = $"""
            [Desktop Entry]
            Type=Service
            MimeType=inode/directory;application/octet-stream;all/allfiles;
            X-KDE-Submenu=CrossSVN
            Actions={string.Join(";", actionsList)};

            {dolphinBody}
            """.Replace("\r\n", "\n");
        File.WriteAllText(Path.Combine(dolphinDir, "crosssvn_dolphin.desktop"), desktopContent, utf8NoBom);

        // Install native Cinnamon Nemo cascading actions (`~/.local/share/nemo/actions/` + `~/.config/nemo/actions-tree.json`)
        InstallLinuxNemoMenus(home, exePath, language);

        return count;
    }

    public static void InstallLinuxNemoMenus(string homeDir, string exePath, string language)
    {
        var utf8NoBom = new UTF8Encoding(false);
        var actionsDir = Path.Combine(homeDir, ".local", "share", "nemo", "actions");
        Directory.CreateDirectory(actionsDir);

        // Remove any stale CrossSVN Nemo actions before regenerating
        foreach (var stale in Directory.EnumerateFiles(actionsDir, "crosssvn_*.nemo_action"))
        {
            try { File.Delete(stale); } catch { }
        }

        var escapedExe = exePath.Replace("'", "'\\''");
        var helperPath = Path.Combine(actionsDir, "crosssvn_invoke.sh");
        var helperScript = $$"""
            #!/usr/bin/env bash
            CMD="$1"
            PARENT_DIR="$2"
            shift 2 || true
            JOINED=""
            for p in "$@"; do
                [ -z "$p" ] && continue
                if [ -z "$JOINED" ]; then
                    JOINED="$p"
                else
                    JOINED="${JOINED}*${p}"
                fi
            done
            if [ -z "$JOINED" ]; then
                JOINED="$PARENT_DIR"
            fi
            if command -v setsid >/dev/null 2>&1; then
                setsid '{{escapedExe}}' --command "$CMD" --path "$JOINED" </dev/null >/dev/null 2>&1 &
            else
                nohup '{{escapedExe}}' --command "$CMD" --path "$JOINED" </dev/null >/dev/null 2>&1 &
            fi
            """.Replace("\r\n", "\n") + "\n";
        File.WriteAllText(helperPath, helperScript, utf8NoBom);
        SetUnixExecutableModeSafe(helperPath);

        var actionUuids = new List<string>(MenuCommands.Length);
        foreach (var item in MenuCommands)
        {
            var uuid = $"crosssvn_{item.Key}.nemo_action";
            actionUuids.Add(uuid);

            var title = item.GetTitle(language);
            var cmd = item.Cmd;
            bool fileOnlyCmd = cmd is "selectdiffleft" or "diffwithleft";
            var selection = fileOnlyCmd ? "s" : (cmd == "diff" ? "notnone" : "any");
            var extensions = fileOnlyCmd ? "nodirs;" : "any;";

            var actionText = $"""
                [Nemo Action]
                Name={title}
                Comment=CrossSVN - {title}
                Exec=<crosssvn_invoke.sh {cmd} %P %F>
                Icon-Name=crosssvn
                Selection={selection}
                Extensions={extensions}
                Quote=double
                """.Replace("\r\n", "\n") + "\n";
            File.WriteAllText(Path.Combine(actionsDir, uuid), actionText, utf8NoBom);
        }

        UpdateNemoActionsTreeJson(homeDir, actionUuids);
    }

    public static void UninstallLinuxNemoMenus(string homeDir)
    {
        var actionsDir = Path.Combine(homeDir, ".local", "share", "nemo", "actions");
        if (Directory.Exists(actionsDir))
        {
            foreach (var f in Directory.EnumerateFiles(actionsDir, "crosssvn_*.nemo_action"))
            {
                try { File.Delete(f); } catch { }
            }
            var helper = Path.Combine(actionsDir, "crosssvn_invoke.sh");
            if (File.Exists(helper))
            {
                try { File.Delete(helper); } catch { }
            }
        }

        var nemoScriptsDir = Path.Combine(homeDir, ".local", "share", "nemo", "scripts", "CrossSVN");
        if (Directory.Exists(nemoScriptsDir))
        {
            try { Directory.Delete(nemoScriptsDir, recursive: true); } catch { }
        }

        UpdateNemoActionsTreeJson(homeDir, actionUuids: null);
    }

    private static void UpdateNemoActionsTreeJson(string homeDir, IReadOnlyList<string>? actionUuids)
    {
        try
        {
            var nemoConfigDir = Path.Combine(homeDir, ".config", "nemo");
            var treePath = Path.Combine(nemoConfigDir, "actions-tree.json");

            JsonObject root;
            if (File.Exists(treePath))
            {
                try
                {
                    root = JsonNode.Parse(File.ReadAllText(treePath, Encoding.UTF8)) as JsonObject ?? new JsonObject();
                }
                catch
                {
                    root = new JsonObject();
                }
            }
            else
            {
                if (actionUuids is null)
                    return;
                root = new JsonObject();
            }

            var toplevel = root["toplevel"] as JsonArray;
            if (toplevel is null)
            {
                toplevel = new JsonArray();
                root["toplevel"] = toplevel;
            }

            // Strip any existing CrossSVN submenu or stray CrossSVN actions while preserving all user entries
            StripCrossSvnNodesFromNemoArray(toplevel);

            if (actionUuids is not null && actionUuids.Count > 0)
            {
                var children = new JsonArray();
                foreach (var uuid in actionUuids)
                {
                    children.Add(new JsonObject
                    {
                        ["uuid"] = uuid,
                        ["type"] = "action",
                        ["user-label"] = null,
                        ["user-icon"] = null,
                        ["accelerator"] = null
                    });
                }

                var submenu = new JsonObject
                {
                    ["uuid"] = "crosssvn_submenu",
                    ["type"] = "submenu",
                    ["user-label"] = "CrossSVN",
                    ["user-icon"] = "crosssvn",
                    ["accelerator"] = null,
                    ["children"] = children
                };
                toplevel.Insert(0, submenu);
            }

            Directory.CreateDirectory(nemoConfigDir);
            var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
            File.WriteAllText(treePath, json, new UTF8Encoding(false));
        }
        catch
        {
        }
    }

    private static void StripCrossSvnNodesFromNemoArray(JsonArray arr)
    {
        for (int i = arr.Count - 1; i >= 0; i--)
        {
            if (arr[i] is not JsonObject obj)
                continue;

            var uuid = obj["uuid"]?.GetValue<string>() ?? string.Empty;
            if (string.Equals(uuid, "crosssvn_submenu", StringComparison.Ordinal) ||
                (uuid.StartsWith("crosssvn_", StringComparison.Ordinal) &&
                 uuid.EndsWith(".nemo_action", StringComparison.Ordinal)))
            {
                arr.RemoveAt(i);
                continue;
            }

            if (obj["children"] is JsonArray nested)
                StripCrossSvnNodesFromNemoArray(nested);
        }
    }

    private static void TryInstallLinuxUserIcon(string homeDir, string exeDir)
    {
        try
        {
            var srcPng = Path.Combine(exeDir, "app.png");
            if (!File.Exists(srcPng))
            {
                var probe = exeDir;
                for (int i = 0; i < 6 && !string.IsNullOrEmpty(probe); i++)
                {
                    var candidate = Path.Combine(probe, "src", "CrossSvn.Gui", "Assets", "Icons", "app.png");
                    if (File.Exists(candidate)) { srcPng = candidate; break; }
                    probe = Path.GetDirectoryName(probe);
                }
            }
            if (!File.Exists(srcPng)) return;

            foreach (var dstDir in new[]
                     {
                         Path.Combine(homeDir, ".local", "share", "pixmaps"),
                         Path.Combine(homeDir, ".local", "share", "icons", "hicolor", "256x256", "apps")
                     })
            {
                Directory.CreateDirectory(dstDir);
                File.Copy(srcPng, Path.Combine(dstDir, "crosssvn.png"), overwrite: true);
            }
        }
        catch
        {
        }
    }

    private static void SetUnixExecutableModeSafe(string path)
    {
        try
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                File.SetUnixFileMode(path,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
        }
        catch { }
    }

    private static void RunReg(string arguments)
    {
        using var proc = Process.Start(new ProcessStartInfo("reg.exe", arguments)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        });
        proc?.WaitForExit(3000);
    }
}
