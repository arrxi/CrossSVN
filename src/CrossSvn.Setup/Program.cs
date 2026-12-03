using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace CrossSvn.Setup;

internal static class Program
{
    public const string AppName = "CrossSVN";
    public const string AppPublisher = "CrossSVN";
    public const string AppExeName = "CrossSVN.exe";
    public const string DaemonExeName = "xsvn-daemon.exe";
    public const string UninstallerExeName = "Uninstall-CrossSVN.exe";
    public const string UninstallRegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\CrossSVN";
    public const string TrailerMagic = "XSVNSET1"; // 8 bytes: [Int64 offset][Int64 length][8-byte magic] = 24 bytes

    [STAThread]
    public static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        var options = SetupCliOptions.Parse(args);
        var selfPath = Process.GetCurrentProcess().MainModule?.FileName ?? Assembly.GetExecutingAssembly().Location;
        bool hasPayload = SetupEngine.TryInspectEmbeddedPayload(selfPath, out long payloadOffset, out long payloadLength);

        bool isUninstallMode = options.Uninstall ||
                               !hasPayload ||
                               string.Equals(Path.GetFileName(selfPath), UninstallerExeName, StringComparison.OrdinalIgnoreCase);

        if (isUninstallMode)
        {
            var installDir = !string.IsNullOrWhiteSpace(options.TargetDirectory)
                ? Path.GetFullPath(options.TargetDirectory!)
                : SetupEngine.ResolveExistingInstallDirectory(selfPath);

            if (options.Silent)
            {
                try
                {
                    SetupEngine.RunUninstall(installDir, null, options.RegisterWindowsUninstaller);
                    SetupEngine.FlushDeferredProcessExitCleanup();
                    return 0;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(ex.Message);
                    return 1;
                }
            }

            Application.Run(new UninstallForm(installDir));
            SetupEngine.FlushDeferredProcessExitCleanup();
            return 0;
        }

        if (options.Silent)
        {
            try
            {
                var targetDir = !string.IsNullOrWhiteSpace(options.TargetDirectory)
                    ? Path.GetFullPath(options.TargetDirectory!)
                    : SetupEngine.GetDefaultInstallDirectory();

                var plan = new InstallPlan
                {
                    SelfExePath = selfPath,
                    PayloadOffset = payloadOffset,
                    PayloadLength = payloadLength,
                    TargetDirectory = targetDir,
                    CreateDesktopShortcut = options.CreateDesktopShortcut,
                    CreateStartMenuShortcut = options.CreateStartMenuShortcut,
                    RegisterExplorerMenu = options.RegisterExplorerMenu,
                    RegisterIconOverlays = options.RegisterIconOverlays,
                    AddToUserPath = options.AddToUserPath,
                    RegisterWindowsUninstaller = options.RegisterWindowsUninstaller
                };

                SetupEngine.RunInstall(plan, null);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
        }

        Application.Run(new SetupWizardForm(selfPath, payloadOffset, payloadLength, options));
        return 0;
    }
}

internal sealed class SetupCliOptions
{
    public bool Silent { get; set; }
    public bool Uninstall { get; set; }
    public string? TargetDirectory { get; set; }
    public bool CreateDesktopShortcut { get; set; } = true;
    public bool CreateStartMenuShortcut { get; set; } = true;
    public bool RegisterExplorerMenu { get; set; } = true;
    public bool RegisterIconOverlays { get; set; } = true;
    public bool? ExplicitOverlaysOverride { get; set; }
    public bool AddToUserPath { get; set; } = true;
    public bool RegisterWindowsUninstaller { get; set; } = true;

    public static SetupCliOptions Parse(string[] args)
    {
        bool tortoiseDetected = SetupEngine.HasTortoiseSvnOverlays();
        var opts = new SetupCliOptions
        {
            RegisterIconOverlays = !tortoiseDetected
        };
        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i] ?? string.Empty;
            if (arg.Equals("/S", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("/SILENT", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("/VERYSILENT", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("--silent", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("-q", StringComparison.OrdinalIgnoreCase))
            {
                opts.Silent = true;
            }
            else if (arg.Equals("/UNINSTALL", StringComparison.OrdinalIgnoreCase) ||
                     arg.Equals("--uninstall", StringComparison.OrdinalIgnoreCase) ||
                     arg.Equals("/U", StringComparison.OrdinalIgnoreCase))
            {
                opts.Uninstall = true;
            }
            else if (arg.StartsWith("--dir=", StringComparison.OrdinalIgnoreCase))
            {
                opts.TargetDirectory = arg.Substring("--dir=".Length).Trim('"');
            }
            else if (arg.StartsWith("/D=", StringComparison.OrdinalIgnoreCase))
            {
                opts.TargetDirectory = arg.Substring("/D=".Length).Trim('"');
            }
            else if (arg.Equals("--dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                opts.TargetDirectory = args[++i].Trim('"');
            }
            else if (arg.Equals("--no-desktop", StringComparison.OrdinalIgnoreCase))
            {
                opts.CreateDesktopShortcut = false;
            }
            else if (arg.Equals("--no-startmenu", StringComparison.OrdinalIgnoreCase))
            {
                opts.CreateStartMenuShortcut = false;
            }
            else if (arg.Equals("--no-menu", StringComparison.OrdinalIgnoreCase))
            {
                opts.RegisterExplorerMenu = false;
            }
            else if (arg.Equals("--overlays", StringComparison.OrdinalIgnoreCase))
            {
                opts.RegisterIconOverlays = true;
                opts.ExplicitOverlaysOverride = true;
            }
            else if (arg.Equals("--no-overlays", StringComparison.OrdinalIgnoreCase))
            {
                opts.RegisterIconOverlays = false;
                opts.ExplicitOverlaysOverride = false;
            }
            else if (arg.Equals("--no-path", StringComparison.OrdinalIgnoreCase))
            {
                opts.AddToUserPath = false;
            }
            else if (arg.Equals("--no-uninstall-reg", StringComparison.OrdinalIgnoreCase))
            {
                opts.RegisterWindowsUninstaller = false;
            }
        }
        return opts;
    }
}

internal sealed class InstallPlan
{
    public string SelfExePath { get; set; } = string.Empty;
    public long PayloadOffset { get; set; }
    public long PayloadLength { get; set; }
    public string TargetDirectory { get; set; } = string.Empty;
    public bool CreateDesktopShortcut { get; set; } = true;
    public bool CreateStartMenuShortcut { get; set; } = true;
    public bool RegisterExplorerMenu { get; set; } = true;
    public bool RegisterIconOverlays { get; set; } = true;
    public bool AddToUserPath { get; set; } = true;
    public bool RegisterWindowsUninstaller { get; set; } = true;
}

internal sealed class InstallProgressReport
{
    public int Percent { get; set; }
    public string StatusText { get; set; } = string.Empty;
}

internal static class SetupEngine
{
    private const int SHCNE_ASSOCCHANGED = 0x08000000;
    private const uint SHCNF_IDLIST = 0x0000;
    private const uint WM_SETTINGCHANGE = 0x001A;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const int CCH_RM_SESSION_KEY = 32;
    private const uint RmForceShutdown = 0x1;
    private const int MOVEFILE_DELAY_UNTIL_REBOOT = 0x00000004;
    private static readonly IntPtr HWND_BROADCAST = new IntPtr(0xffff);

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public int dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd,
        uint Msg,
        UIntPtr wParam,
        string lParam,
        uint fuFlags,
        uint uTimeout,
        out UIntPtr lpdwResult);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, StringBuilder strSessionKey);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(
        uint dwSessionHandle,
        uint nFiles,
        string[]? rgsFilenames,
        uint nApplications,
        RM_UNIQUE_PROCESS[]? rgApplications,
        uint nServices,
        string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmShutdown(uint dwSessionHandle, uint lActionFlags, IntPtr fnStatus);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmRestart(uint dwSessionHandle, int dwRestartFlags, IntPtr fnStatus);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint dwSessionHandle);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool MoveFileEx(string lpExistingFileName, string? lpNewFileName, int dwFlags);

    public static string GetAppVersion()
    {
        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        return ver is not null ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : "0.1.0";
    }

    public static string GetDefaultInstallDirectory()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(Program.UninstallRegistrySubKey, writable: false);
            var existing = key?.GetValue("InstallLocation") as string;
            if (!string.IsNullOrWhiteSpace(existing))
                return existing!;
        }
        catch { }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "Programs", Program.AppName);
    }

    public static string ResolveExistingInstallDirectory(string selfPath)
    {
        var selfDir = Path.GetDirectoryName(Path.GetFullPath(selfPath)) ?? string.Empty;
        if (!string.IsNullOrEmpty(selfDir) && File.Exists(Path.Combine(selfDir, Program.AppExeName)))
            return selfDir;

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(Program.UninstallRegistrySubKey, writable: false);
            var existing = key?.GetValue("InstallLocation") as string;
            if (!string.IsNullOrWhiteSpace(existing))
                return existing!;
        }
        catch { }

        return selfDir;
    }

    public static bool HasTortoiseSvnOverlays()
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\ShellIconOverlayIdentifiers",
                writable: false);
            if (key is null) return false;
            foreach (var sub in key.GetSubKeyNames())
            {
                if (sub is not null && sub.IndexOf("Tortoise", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
        }
        catch { }
        return false;
    }

    public static bool IsSvnCliAvailable(out string svnVersion)
    {
        svnVersion = string.Empty;
        try
        {
            using var proc = Process.Start(new ProcessStartInfo("svn", "--version --quiet")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (proc is null) return false;
            var output = proc.StandardOutput.ReadToEnd().Trim();
            proc.WaitForExit(2000);
            if (proc.ExitCode == 0 && !string.IsNullOrEmpty(output))
            {
                svnVersion = output;
                return true;
            }
        }
        catch { }
        return false;
    }

    public static bool TryInspectEmbeddedPayload(string exePath, out long payloadOffset, out long payloadLength)
    {
        payloadOffset = 0;
        payloadLength = 0;

        try
        {
            if (!File.Exists(exePath)) return false;
            using var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length < 64) return false;

            fs.Seek(-24, SeekOrigin.End);
            using var br = new BinaryReader(fs, Encoding.ASCII, leaveOpen: true);
            long offset = br.ReadInt64();
            long length = br.ReadInt64();
            var magicBytes = br.ReadBytes(8);
            var magic = Encoding.ASCII.GetString(magicBytes);

            if (!string.Equals(magic, Program.TrailerMagic, StringComparison.Ordinal))
                return false;

            if (offset <= 0 || length <= 0 || offset + length + 24 > fs.Length)
                return false;

            payloadOffset = offset;
            payloadLength = length;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static (long UncompressedBytes, int FileCount) InspectPayloadStats(string exePath, long payloadOffset, long payloadLength)
    {
        try
        {
            using var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sub = new BoundedReadOnlyStream(fs, payloadOffset, payloadLength);
            using var zip = new ZipArchive(sub, ZipArchiveMode.Read, leaveOpen: true);
            long total = 0;
            int files = 0;
            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;
                total += entry.Length;
                files++;
            }
            return (total, files);
        }
        catch
        {
            return (payloadLength * 2, 0);
        }
    }

    public static void RunInstall(InstallPlan plan, IProgress<InstallProgressReport>? progress)
    {
        var targetDir = Path.GetFullPath(plan.TargetDirectory.Trim());
        Report(progress, 2, "正在检查正在运行的旧版本进程...");
        StopRunningProcessesInDirectory(targetDir);

        Report(progress, 5, $"正在准备目标目录: {targetDir}");
        Directory.CreateDirectory(targetDir);
        PurgeStalePendingDeletes(targetDir);
        TryDeleteFile(Path.Combine(targetDir, "xsvn-gui.exe"));
        TryDeleteFile(Path.Combine(targetDir, "xsvn-gui.dll"));
        TryDeleteFile(Path.Combine(targetDir, "xsvn-gui.pdb"));

        long extractedBytes = 0;
        using (var fs = new FileStream(plan.SelfExePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            using var sub = new BoundedReadOnlyStream(fs, plan.PayloadOffset, plan.PayloadLength);
            using var zip = new ZipArchive(sub, ZipArchiveMode.Read, leaveOpen: true);

            var fileEntries = new List<ZipArchiveEntry>();
            foreach (var entry in zip.Entries)
            {
                if (!string.IsNullOrEmpty(entry.Name))
                    fileEntries.Add(entry);
            }

            int totalCount = Math.Max(1, fileEntries.Count);
            for (int i = 0; i < fileEntries.Count; i++)
            {
                var entry = fileEntries[i];
                var relPath = entry.FullName.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
                var destPath = Path.GetFullPath(Path.Combine(targetDir, relPath));

                // Path-traversal guard
                var normalizedRoot = targetDir.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                    ? targetDir
                    : targetDir + Path.DirectorySeparatorChar;
                if (!destPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
                    continue;

                var parentDir = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(parentDir))
                    Directory.CreateDirectory(parentDir);

                if (File.Exists(destPath))
                {
                    try { File.SetAttributes(destPath, FileAttributes.Normal); } catch { }
                    if (!CanOpenFileExclusively(destPath))
                        EvictLockedFileToPendingDelete(destPath);
                }

                int pct = 8 + (int)Math.Round((i + 1) * 74.0 / totalCount);
                Report(progress, pct, $"正在释放文件 ({i + 1}/{totalCount}): {entry.FullName}");

                using (var entryStream = entry.Open())
                using (var outStream = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    entryStream.CopyTo(outStream);
                }

                extractedBytes += entry.Length;
            }

            // Write standalone ~65KB Uninstaller stub (the PE portion before PayloadOffset)
            Report(progress, 85, "正在生成卸载程序 (Uninstall-CrossSVN.exe)...");
            var uninstallerPath = Path.Combine(targetDir, Program.UninstallerExeName);
            if (!string.Equals(Path.GetFullPath(plan.SelfExePath), Path.GetFullPath(uninstallerPath), StringComparison.OrdinalIgnoreCase))
            {
                if (File.Exists(uninstallerPath))
                {
                    try { File.SetAttributes(uninstallerPath, FileAttributes.Normal); } catch { }
                    if (!CanOpenFileExclusively(uninstallerPath))
                        EvictLockedFileToPendingDelete(uninstallerPath);
                }
                fs.Seek(0, SeekOrigin.Begin);
                using var uninsOut = new FileStream(uninstallerPath, FileMode.Create, FileAccess.Write, FileShare.None);
                CopyExactBytes(fs, uninsOut, plan.PayloadOffset);
                extractedBytes += plan.PayloadOffset;
            }
        }

        var guiExePath = Path.Combine(targetDir, Program.AppExeName);
        var daemonExePath = Path.Combine(targetDir, Program.DaemonExeName);
        var uninsExePath = Path.Combine(targetDir, Program.UninstallerExeName);
        var appIcoPath = Path.Combine(targetDir, "Assets", "Icons", "app.ico");
        var iconSpec = File.Exists(appIcoPath) ? $"{appIcoPath},0" : $"{guiExePath},0";

        if (plan.RegisterExplorerMenu && File.Exists(daemonExePath) && File.Exists(guiExePath))
        {
            Report(progress, 88, "正在注册 Windows 资源管理器右键菜单「CrossSVN」...");
            RunProcessSilent(daemonExePath, $"--install-menu \"{guiExePath}\"");
        }

        if (File.Exists(daemonExePath))
        {
            ConfigureDaemonAutostartRegistry(daemonExePath, enable: true);
        }

        if (plan.RegisterIconOverlays && File.Exists(daemonExePath) && File.Exists(Path.Combine(targetDir, "CrossSvnShellExt.dll")))
        {
            Report(progress, 90, "正在注册资源管理器文件/文件夹 SVN 状态角标 (绿勾/红叹号)...");
            InstallWindowsIconOverlays(daemonExePath, targetDir);
        }

        if (File.Exists(daemonExePath))
        {
            StartDaemonDetached(daemonExePath);
        }

        if (plan.CreateDesktopShortcut && File.Exists(guiExePath))
        {
            Report(progress, 92, "正在创建桌面快捷方式...");
            var desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "CrossSVN.lnk");
            CreateShortcut(desktopLnk, guiExePath, string.Empty, targetDir, iconSpec, "CrossSVN - 跨平台图形化 SVN 客户端");
        }

        if (plan.CreateStartMenuShortcut && File.Exists(guiExePath))
        {
            Report(progress, 95, "正在创建开始菜单程序组...");
            var startProgramDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Program.AppName);
            Directory.CreateDirectory(startProgramDir);
            CreateShortcut(
                Path.Combine(startProgramDir, "CrossSVN.lnk"),
                guiExePath,
                string.Empty,
                targetDir,
                iconSpec,
                "CrossSVN - 跨平台图形化 SVN 客户端");
            CreateShortcut(
                Path.Combine(startProgramDir, "卸载 CrossSVN.lnk"),
                uninsExePath,
                "--uninstall",
                targetDir,
                $"{uninsExePath},0",
                "卸载 CrossSVN");
        }

        if (plan.AddToUserPath)
        {
            Report(progress, 97, "正在配置当前用户 PATH 环境变量...");
            UpdateCurrentUserPath(targetDir, add: true);
        }

        if (plan.RegisterWindowsUninstaller)
        {
            Report(progress, 99, "正在写入 Windows 应用卸载注册表信息...");
            RegisterUninstallEntry(targetDir, guiExePath, uninsExePath, extractedBytes);
        }
        NotifyShellChanged();

        Report(progress, 100, "安装完成！");
    }

    public static void RunUninstall(string installDir, IProgress<InstallProgressReport>? progress, bool cleanGlobalShortcutsAndRegistry = true)
    {
        var fullDir = Path.GetFullPath(installDir);
        var shellDllPath = Path.Combine(fullDir, "CrossSvnShellExt.dll");

        Report(progress, 10, "正在关闭运行中的 CrossSVN 进程...");
        StopRunningProcessesInDirectory(fullDir);
        PurgeStalePendingDeletes(fullDir);

        if (cleanGlobalShortcutsAndRegistry)
        {
            ConfigureDaemonAutostartRegistry(string.Empty, enable: false);

            var daemonExePath = Path.Combine(fullDir, Program.DaemonExeName);
            Report(progress, 24, "正在移除资源管理器右键菜单与协议注册项...");
            if (File.Exists(daemonExePath))
                RunProcessSilent(daemonExePath, "--uninstall-menu");
            else
                CleanupContextMenuFallback();

            // Always unregister HKLM COM overlay keys regardless of whether xsvn-daemon.exe still exists
            if (IsWindowsOverlayRegistered())
            {
                Report(progress, 36, "正在移除系统文件状态角标扩展并重启资源管理器...");
                UninstallWindowsIconOverlays(daemonExePath, shellDllPath, fullDir);
            }

            Report(progress, 52, "正在清理桌面与开始菜单快捷方式...");
            var desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "CrossSVN.lnk");
            TryDeleteFile(desktopLnk);

            var startProgramDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Program.AppName);
            if (Directory.Exists(startProgramDir))
            {
                try { Directory.Delete(startProgramDir, recursive: true); } catch { }
            }

            Report(progress, 66, "正在从用户 PATH 环境变量移除安装路径...");
            UpdateCurrentUserPath(fullDir, add: false);

            Report(progress, 78, "正在清理系统卸载注册表项...");
            try { Registry.CurrentUser.DeleteSubKeyTree(Program.UninstallRegistrySubKey, throwOnMissingSubKey: false); } catch { }
        }

        // Release CrossSvnShellExt.dll from explorer.exe BEFORE deleting directory contents
        if (File.Exists(shellDllPath) && !CanOpenFileExclusively(shellDllPath))
        {
            Report(progress, 85, "正在重启 Windows 资源管理器以释放状态角标组件 (CrossSvnShellExt.dll)...");
            ReleaseExplorerLockAndDeleteDll(shellDllPath);
        }

        Report(progress, 92, "正在移除程序文件...");
        var selfPath = Path.GetFullPath(Process.GetCurrentProcess().MainModule?.FileName ?? Assembly.GetExecutingAssembly().Location);
        bool selfInsideInstallDir = false;

        if (Directory.Exists(fullDir))
        {
            foreach (var file in Directory.GetFiles(fullDir, "*", SearchOption.AllDirectories))
            {
                if (string.Equals(Path.GetFullPath(file), selfPath, StringComparison.OrdinalIgnoreCase))
                {
                    selfInsideInstallDir = true;
                    continue;
                }
                TryDeleteOrEvictFile(file);
            }

            // Delete empty subdirectories bottom-up
            var subDirs = Directory.GetDirectories(fullDir, "*", SearchOption.AllDirectories);
            Array.Sort(subDirs, (a, b) => b.Length.CompareTo(a.Length));
            foreach (var dir in subDirs)
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }

            if (selfInsideInstallDir)
            {
                // Move running Uninstall-CrossSVN.exe out of installDir into %TEMP% immediately so installDir can be removed right now,
                // then delete the moved .exe as soon as UninstallForm exits!
                var movedSelf = EvictLockedFileToPendingDelete(selfPath) ?? selfPath;
                QueueDeferredProcessExitCleanup(movedSelf, fullDir);
            }

            try { Directory.Delete(fullDir, recursive: true); } catch { }
        }

        NotifyShellChanged();
        RefreshWindowsIconCache();
        Report(progress, 100, "卸载已完成！");
    }

    private static void RegisterUninstallEntry(string installDir, string guiExePath, string uninsExePath, long totalBytes)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Program.UninstallRegistrySubKey);
        if (key is null) return;

        key.SetValue("DisplayName", Program.AppName, RegistryValueKind.String);
        key.SetValue("DisplayVersion", GetAppVersion(), RegistryValueKind.String);
        key.SetValue("Publisher", Program.AppPublisher, RegistryValueKind.String);
        key.SetValue("DisplayIcon", $"{guiExePath},0", RegistryValueKind.String);
        key.SetValue("InstallLocation", installDir, RegistryValueKind.String);
        key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"), RegistryValueKind.String);
        key.SetValue("UninstallString", $"\"{uninsExePath}\" --uninstall", RegistryValueKind.String);
        key.SetValue("QuietUninstallString", $"\"{uninsExePath}\" --uninstall --silent", RegistryValueKind.String);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        key.SetValue("EstimatedSize", (int)Math.Max(1, totalBytes / 1024), RegistryValueKind.DWord);
    }

    private static void UpdateCurrentUserPath(string targetDir, bool add)
    {
        try
        {
            using var envKey = Registry.CurrentUser.OpenSubKey("Environment", writable: true);
            if (envKey is null) return;

            var rawPath = envKey.GetValue("Path", string.Empty, RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? string.Empty;
            var parts = new List<string>(rawPath.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries));
            var normTarget = targetDir.TrimEnd('\\', '/');

            int existingIdx = parts.FindIndex(p =>
                string.Equals(p.Trim().Trim('"').TrimEnd('\\', '/'), normTarget, StringComparison.OrdinalIgnoreCase));

            bool changed = false;
            if (add && existingIdx < 0)
            {
                parts.Add(targetDir);
                changed = true;
            }
            else if (!add && existingIdx >= 0)
            {
                parts.RemoveAt(existingIdx);
                changed = true;
            }

            if (changed)
            {
                envKey.SetValue("Path", string.Join(";", parts), RegistryValueKind.ExpandString);
                SendMessageTimeout(HWND_BROADCAST, WM_SETTINGCHANGE, UIntPtr.Zero, "Environment", SMTO_ABORTIFHUNG, 1500, out _);
            }
        }
        catch { }
    }

    private static void CreateShortcut(
        string shortcutPath,
        string targetPath,
        string arguments,
        string workingDirectory,
        string iconLocation,
        string description)
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return;
            var shell = Activator.CreateInstance(shellType);
            if (shell is null) return;

            try
            {
                var shortcut = shellType.InvokeMember(
                    "CreateShortcut",
                    BindingFlags.InvokeMethod,
                    null,
                    shell,
                    new object[] { shortcutPath });
                if (shortcut is null) return;

                var scType = shortcut.GetType();
                scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { targetPath });
                if (!string.IsNullOrEmpty(arguments))
                    scType.InvokeMember("Arguments", BindingFlags.SetProperty, null, shortcut, new object[] { arguments });
                scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { workingDirectory });
                scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { iconLocation });
                scType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { description });
                scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, Array.Empty<object>());

                if (Marshal.IsComObject(shortcut))
                    Marshal.FinalReleaseComObject(shortcut);
            }
            finally
            {
                if (Marshal.IsComObject(shell))
                    Marshal.FinalReleaseComObject(shell);
            }
        }
        catch { }
    }

    private static void StopRunningProcessesInDirectory(string targetDir)
    {
        if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir))
            return;

        var normDir = Path.GetFullPath(targetDir).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        int currentPid = Process.GetCurrentProcess().Id;

        foreach (var procName in new[] { "CrossSVN", "xsvn-gui", "xsvn-daemon", "xsubwcrev" })
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(procName))
                {
                    using (p)
                    {
                        if (p.Id == currentPid) continue;
                        try
                        {
                            var modPath = p.MainModule?.FileName;
                            if (string.IsNullOrEmpty(modPath) ||
                                !Path.GetFullPath(modPath!).StartsWith(normDir, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            if (p.CloseMainWindow())
                                p.WaitForExit(800);
                            if (!p.HasExited)
                            {
                                p.Kill();
                                p.WaitForExit(3000);
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }
    }

    private static void CleanupContextMenuFallback()
    {
        foreach (var regKey in new[]
                 {
                     @"Software\Classes\*\shellex\ContextMenuHandlers\CrossSVN",
                     @"Software\Classes\Directory\shellex\ContextMenuHandlers\CrossSVN",
                     @"Software\Classes\Directory\Background\shellex\ContextMenuHandlers\CrossSVN",
                     @"Software\Classes\Drive\shellex\ContextMenuHandlers\CrossSVN",
                     @"Software\Classes\CLSID\{9B4F25E1-7C14-4C93-95D0-2E68F3C8A210}",
                     @"Software\Classes\Directory\ContextMenus\CrossSVN",
                     @"Software\Classes\Directory\ContextMenus\CrossSVNFiles",
                     @"Software\Classes\Directory\shell\CrossSVN",
                     @"Software\Classes\Directory\Background\shell\CrossSVN",
                     @"Software\Classes\Drive\shell\CrossSVN",
                     @"Software\Classes\*\shell\CrossSVN",
                     @"Software\Classes\tsvncmd",
                     @"Software\Classes\xsvncmd"
                 })
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(regKey, throwOnMissingSubKey: false); } catch { }
        }
    }

    private static string? _deferredSelfExeToDelete;
    private static string? _deferredInstallDirToDelete;

    private static void QueueDeferredProcessExitCleanup(string selfExe, string installDir)
    {
        _deferredSelfExeToDelete = selfExe;
        _deferredInstallDirToDelete = installDir;
    }

    public static void FlushDeferredProcessExitCleanup()
    {
        var selfExe = _deferredSelfExeToDelete;
        var installDir = _deferredInstallDirToDelete;
        if (string.IsNullOrEmpty(selfExe) && string.IsNullOrEmpty(installDir))
            return;

        _deferredSelfExeToDelete = null;
        _deferredInstallDirToDelete = null;

        try
        {
            var sb = new StringBuilder("/C ");
            if (!string.IsNullOrEmpty(selfExe))
            {
                sb.Append($"for /L %i in (1,1,15) do @(if exist \"{selfExe}\" (del /f /q \"{selfExe}\" >nul 2>&1 & ping 127.0.0.1 -n 2 >nul))");
            }
            if (!string.IsNullOrEmpty(installDir))
            {
                if (sb.Length > 3) sb.Append(" & ");
                sb.Append($"if exist \"{installDir}\" rmdir /s /q \"{installDir}\" >nul 2>&1");
            }

            Process.Start(new ProcessStartInfo("cmd.exe", sb.ToString())
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetTempPath()
            });
        }
        catch { }
    }

    private static void RunProcessSilent(string exePath, string arguments)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo(exePath, arguments)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory
            });
            proc?.WaitForExit(8000);
        }
        catch { }
    }

    private static void CopyExactBytes(Stream source, Stream destination, long count)
    {
        var buffer = new byte[65536];
        long remaining = count;
        while (remaining > 0)
        {
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int read = source.Read(buffer, 0, toRead);
            if (read <= 0) break;
            destination.Write(buffer, 0, read);
            remaining -= read;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
        }
        catch { }
    }

    private static void NotifyShellChanged()
    {
        try { SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero); } catch { }
    }

    private static void RefreshWindowsIconCache()
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo("ie4uinit.exe", "-show")
            {
                CreateNoWindow = true,
                UseShellExecute = false
            });
            proc?.WaitForExit(3000);
        }
        catch { }
    }

    private static bool IsCurrentProcessAdmin()
    {
        try
        {
            using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
            var pr = new System.Security.Principal.WindowsPrincipal(id);
            return pr.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsWindowsOverlayRegistered()
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using (var clsidKey = hklm.OpenSubKey(@"Software\Classes\CLSID\{9B4F25E1-7C14-4C93-95D0-2E68F3C8A201}", writable: false))
            {
                if (clsidKey is not null) return true;
            }

            using var overlayRoot = hklm.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\ShellIconOverlayIdentifiers", writable: false);
            if (overlayRoot is not null)
            {
                foreach (var sub in overlayRoot.GetSubKeyNames())
                {
                    if (sub is not null && sub.IndexOf("CrossSVN", StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                }
            }
        }
        catch
        {
        }
        return false;
    }

    private static void ConfigureDaemonAutostartRegistry(string daemonExePath, bool enable)
    {
        try
        {
            using var runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (runKey is null) return;
            if (enable && !string.IsNullOrEmpty(daemonExePath))
                runKey.SetValue("CrossSVN.Daemon", $"\"{daemonExePath}\" --background", RegistryValueKind.String);
            else
                runKey.DeleteValue("CrossSVN.Daemon", throwOnMissingValue: false);
        }
        catch { }
    }

    private static void StartDaemonDetached(string daemonExePath)
    {
        try
        {
            Process.Start(new ProcessStartInfo(daemonExePath, "--background")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(daemonExePath) ?? Environment.CurrentDirectory
            });
        }
        catch { }
    }

    private static void InstallWindowsIconOverlays(string daemonExePath, string targetDir)
    {
        try
        {
            var args = $"--install-overlays \"{targetDir}\" --restart-explorer";
            if (IsCurrentProcessAdmin())
            {
                RunProcessSilent(daemonExePath, args);
            }
            else
            {
                using var proc = Process.Start(new ProcessStartInfo(daemonExePath, args)
                {
                    UseShellExecute = true,
                    Verb = "runas"
                });
                proc?.WaitForExit(15000);
            }
        }
        catch { }
    }

    private static void UninstallWindowsIconOverlays(string daemonExePath, string shellDllPath, string targetDir)
    {
        try
        {
            bool elevated = IsCurrentProcessAdmin();
            if (File.Exists(daemonExePath))
            {
                var args = $"--uninstall-overlays \"{targetDir}\" --restart-explorer";
                if (elevated)
                {
                    RunProcessSilent(daemonExePath, args);
                }
                else
                {
                    using var proc = Process.Start(new ProcessStartInfo(daemonExePath, args)
                    {
                        UseShellExecute = true,
                        Verb = "runas"
                    });
                    proc?.WaitForExit(15000);
                }
                return;
            }

            if (File.Exists(shellDllPath))
            {
                var cmdArgs = $"/c regsvr32.exe /u /s \"{shellDllPath}\" & taskkill /f /im explorer.exe >nul 2>&1 & start \"\" explorer.exe";
                if (elevated)
                {
                    RunProcessSilent("cmd.exe", cmdArgs);
                }
                else
                {
                    using var proc = Process.Start(new ProcessStartInfo("cmd.exe", cmdArgs)
                    {
                        UseShellExecute = true,
                        Verb = "runas",
                        WindowStyle = ProcessWindowStyle.Hidden
                    });
                    proc?.WaitForExit(15000);
                }
                return;
            }

            // Fallback when both daemon & DLL were already removed on an earlier partial attempt
            var regParts = new List<string>();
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
                    regParts.Add($"reg delete \"HKLM\\Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\ShellIconOverlayIdentifiers\\{prefix}{suffix}\" /f >nul 2>&1");
                }
            }
            for (int i = 1; i <= 6; i++)
            {
                regParts.Add($"reg delete \"HKLM\\Software\\Classes\\CLSID\\{{9B4F25E1-7C14-4C93-95D0-2E68F3C8A20{i}}}\" /f >nul 2>&1");
            }
            regParts.Add("reg delete \"HKLM\\Software\\Classes\\CLSID\\{9B4F25E1-7C14-4C93-95D0-2E68F3C8A210}\" /f >nul 2>&1");
            regParts.Add("reg delete \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Shell Extensions\\Approved\" /v \"{9B4F25E1-7C14-4C93-95D0-2E68F3C8A210}\" /f >nul 2>&1");
            regParts.Add("taskkill /f /im explorer.exe >nul 2>&1");
            regParts.Add("start \"\" explorer.exe");
            var regCleanupCmd = "/c " + string.Join(" & ", regParts);
            if (elevated)
            {
                RunProcessSilent("cmd.exe", regCleanupCmd);
            }
            else
            {
                using var proc = Process.Start(new ProcessStartInfo("cmd.exe", regCleanupCmd)
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                });
                proc?.WaitForExit(15000);
            }
        }
        catch { }
    }

    private static bool CanOpenFileExclusively(string path)
    {
        if (!File.Exists(path)) return true;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Gracefully shuts down ONLY <c>explorer.exe</c> via Windows Restart Manager (<c>rstrtmgr.dll</c>),
    /// deletes <c>CrossSvnShellExt.dll</c> immediately while Explorer's image mapping is released,
    /// and restarts <c>explorer.exe</c> without affecting any other user applications.
    /// </summary>
    private static void ReleaseExplorerLockAndDeleteDll(string shellDllPath)
    {
        uint rmSession = 0;
        bool rmStarted = false;
        bool explorerStopped = false;
        var fullDll = Path.GetFullPath(shellDllPath);

        try
        {
            var rmProcs = new List<RM_UNIQUE_PROCESS>();
            var matchingExplorerPids = new List<int>();
            foreach (var p in Process.GetProcessesByName("explorer"))
            {
                using (p)
                {
                    try
                    {
                        bool hasModule = false;
                        try
                        {
                            foreach (ProcessModule mod in p.Modules)
                            {
                                var modFile = mod?.FileName;
                                if (!string.IsNullOrEmpty(modFile) &&
                                    string.Equals(Path.GetFullPath(modFile!), fullDll, StringComparison.OrdinalIgnoreCase))
                                {
                                    hasModule = true;
                                    break;
                                }
                            }
                        }
                        catch
                        {
                            // If explorer runs under a different integrity level and Modules cannot be inspected, assume it may hold the lock
                            hasModule = true;
                        }

                        if (!hasModule)
                            continue;

                        matchingExplorerPids.Add(p.Id);
                        try
                        {
                            long ft = p.StartTime.ToFileTimeUtc();
                            rmProcs.Add(new RM_UNIQUE_PROCESS
                            {
                                dwProcessId = p.Id,
                                ProcessStartTime = new System.Runtime.InteropServices.ComTypes.FILETIME
                                {
                                    dwLowDateTime = unchecked((int)(ft & 0xFFFFFFFFL)),
                                    dwHighDateTime = unchecked((int)((ft >> 32) & 0xFFFFFFFFL))
                                }
                            });
                        }
                        catch
                        {
                            // Elevated explorer.exe throws Access Denied on StartTime when uninstaller is non-elevated
                        }
                    }
                    catch { }
                }
            }

            if (rmProcs.Count > 0)
            {
                var sessionKey = new StringBuilder(CCH_RM_SESSION_KEY + 1);
                if (RmStartSession(out rmSession, 0, sessionKey) == 0)
                {
                    rmStarted = true;
                    var arr = rmProcs.ToArray();
                    if (RmRegisterResources(rmSession, 0, null, (uint)arr.Length, arr, 0, null) == 0 &&
                        RmShutdown(rmSession, RmForceShutdown, IntPtr.Zero) == 0)
                    {
                        explorerStopped = true;
                    }
                }
            }

            // Fallback if Restart Manager could not shut down matching explorer.exe (including elevated Explorer)
            if (!explorerStopped && matchingExplorerPids.Count > 0)
            {
                foreach (int pid in matchingExplorerPids)
                {
                    try
                    {
                        using var p = Process.GetProcessById(pid);
                        p.Kill();
                        p.WaitForExit(3000);
                        explorerStopped = true;
                    }
                    catch { }
                }

                if (!explorerStopped && !IsCurrentProcessAdmin())
                {
                    try
                    {
                        using var proc = Process.Start(new ProcessStartInfo("taskkill.exe", "/f /im explorer.exe")
                        {
                            UseShellExecute = true,
                            Verb = "runas",
                            WindowStyle = ProcessWindowStyle.Hidden
                        });
                        proc?.WaitForExit(8000);
                        explorerStopped = Process.GetProcessesByName("explorer").Length == 0;
                    }
                    catch { }
                }
            }

            // Delete CrossSvnShellExt.dll while explorer.exe is stopped (retry up to ~2.5s for kernel section teardown)
            for (int i = 0; i < 25 && File.Exists(shellDllPath); i++)
            {
                try
                {
                    File.SetAttributes(shellDllPath, FileAttributes.Normal);
                    File.Delete(shellDllPath);
                    break;
                }
                catch
                {
                    if (!explorerStopped) break;
                    Thread.Sleep(100);
                }
            }

            // If a non-Explorer process (e.g. an app's Open File dialog) still maps the DLL, evict it out of installDir
            if (File.Exists(shellDllPath))
                EvictLockedFileToPendingDelete(shellDllPath);
        }
        catch
        {
        }
        finally
        {
            if (rmStarted)
            {
                try
                {
                    if (explorerStopped)
                        RmRestart(rmSession, 0, IntPtr.Zero);
                }
                catch { }
                try { RmEndSession(rmSession); } catch { }
            }

            if (explorerStopped)
                EnsureExplorerRunning();
        }
    }

    private static void EnsureExplorerRunning()
    {
        try
        {
            if (Process.GetProcessesByName("explorer").Length == 0)
            {
                var winExplorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                Process.Start(new ProcessStartInfo(File.Exists(winExplorer) ? winExplorer : "explorer.exe")
                {
                    UseShellExecute = true
                });
            }
        }
        catch { }
    }

    private static void TryDeleteOrEvictFile(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
        }
        catch
        {
            EvictLockedFileToPendingDelete(path);
        }
    }

    /// <summary>
    /// Moves an in-use mapped DLL/EXE out of the installation directory into <c>%TEMP%</c> (same-volume atomic rename)
    /// and schedules delayed deletion on reboot so the installation folder can always be cleanly removed or overwritten.
    /// </summary>
    private static string? EvictLockedFileToPendingDelete(string lockedPath)
    {
        if (!File.Exists(lockedPath)) return null;
        try
        {
            var tempTrashDir = Path.Combine(Path.GetTempPath(), "CrossSVN_PendingDelete");
            Directory.CreateDirectory(tempTrashDir);
            var destInTemp = Path.Combine(tempTrashDir, $"{Path.GetFileName(lockedPath)}.{Guid.NewGuid():N}.old");

            var srcRoot = Path.GetPathRoot(Path.GetFullPath(lockedPath)) ?? string.Empty;
            var tmpRoot = Path.GetPathRoot(Path.GetFullPath(destInTemp)) ?? string.Empty;

            if (string.Equals(srcRoot, tmpRoot, StringComparison.OrdinalIgnoreCase))
            {
                File.Move(lockedPath, destInTemp);
                try { MoveFileEx(destInTemp, null, MOVEFILE_DELAY_UNTIL_REBOOT); } catch { }
                return destInTemp;
            }

            // Different drive letter: move to root-level temp file outside installDir on the same volume, or rename in-place
            var parentOfInstall = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(lockedPath)));
            if (!string.IsNullOrEmpty(parentOfInstall) && Directory.Exists(parentOfInstall))
            {
                var siblingTemp = Path.Combine(parentOfInstall, $".crosssvn_del_{Guid.NewGuid():N}.old");
                File.Move(lockedPath, siblingTemp);
                try { File.SetAttributes(siblingTemp, FileAttributes.Hidden | FileAttributes.Temporary); } catch { }
                try { MoveFileEx(siblingTemp, null, MOVEFILE_DELAY_UNTIL_REBOOT); } catch { }
                return siblingTemp;
            }

            var inlineOld = lockedPath + $".{Guid.NewGuid():N}.old";
            File.Move(lockedPath, inlineOld);
            try { MoveFileEx(inlineOld, null, MOVEFILE_DELAY_UNTIL_REBOOT); } catch { }
            return inlineOld;
        }
        catch
        {
            return null;
        }
    }

    private static void PurgeStalePendingDeletes(string? targetDir)
    {
        try
        {
            var tempTrashDir = Path.Combine(Path.GetTempPath(), "CrossSVN_PendingDelete");
            if (Directory.Exists(tempTrashDir))
            {
                foreach (var f in Directory.GetFiles(tempTrashDir))
                    TryDeleteFile(f);
                if (Directory.GetFiles(tempTrashDir).Length == 0)
                    Directory.Delete(tempTrashDir, recursive: false);
            }
        }
        catch { }

        if (!string.IsNullOrWhiteSpace(targetDir) && Directory.Exists(targetDir))
        {
            try
            {
                foreach (var oldFile in Directory.GetFiles(targetDir, "*.old", SearchOption.AllDirectories))
                    TryDeleteFile(oldFile);
            }
            catch { }
        }
    }

    private static void Report(IProgress<InstallProgressReport>? progress, int pct, string text)
    {
        progress?.Report(new InstallProgressReport { Percent = pct, StatusText = text });
    }
}

internal sealed class BoundedReadOnlyStream : Stream
{
    private readonly Stream _inner;
    private readonly long _offset;
    private readonly long _length;
    private long _position;

    public BoundedReadOnlyStream(Stream inner, long offset, long length)
    {
        _inner = inner;
        _offset = offset;
        _length = length;
        _position = 0;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (count <= 0 || _position >= _length) return 0;
        int toRead = (int)Math.Min(count, _length - _position);
        _inner.Position = _offset + _position;
        int read = _inner.Read(buffer, offset, toRead);
        _position += read;
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _length + offset,
            _ => _position
        };
        if (target < 0) target = 0;
        if (target > _length) target = _length;
        _position = target;
        return _position;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

internal sealed class SetupWizardForm : Form
{
    private readonly string _selfExePath;
    private readonly long _payloadOffset;
    private readonly long _payloadLength;
    private readonly long _requiredBytes;

    private readonly Panel _pageConfig;
    private readonly Panel _pageProgress;
    private readonly Panel _pageFinish;

    private readonly TextBox _dirBox;
    private readonly Label _spaceLabel;
    private readonly CheckBox _chkDesktop;
    private readonly CheckBox _chkStartMenu;
    private readonly CheckBox _chkExplorerMenu;
    private readonly CheckBox _chkIconOverlays;
    private readonly CheckBox _chkUserPath;

    private readonly ProgressBar _progressBar;
    private readonly Label _progressTitleLabel;
    private readonly Label _progressDetailLabel;
    private readonly TextBox _logBox;

    private readonly Label _finishSummaryLabel;
    private readonly CheckBox _chkLaunchNow;

    private readonly Button _btnPrimary;
    private readonly Button _btnCancel;

    private int _step; // 0 = config, 1 = installing, 2 = finished
    private bool _isInstalling;

    public SetupWizardForm(string selfExePath, long payloadOffset, long payloadLength, SetupCliOptions cliDefaults)
    {
        _selfExePath = selfExePath;
        _payloadOffset = payloadOffset;
        _payloadLength = payloadLength;
        (_requiredBytes, _) = SetupEngine.InspectPayloadStats(selfExePath, payloadOffset, payloadLength);

        var version = SetupEngine.GetAppVersion();
        Text = $"CrossSVN v{version} 安装向导";
        Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(620, 445);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(248, 250, 252);

        try { Icon = Icon.ExtractAssociatedIcon(selfExePath); } catch { }

        // Top Header Banner
        var header = new Panel
        {
            Dock = DockStyle.Top,
            Height = 76,
            BackColor = Color.White
        };
        header.Paint += (_, e) =>
        {
            using var pen = new Pen(Color.FromArgb(226, 232, 240), 1);
            e.Graphics.DrawLine(pen, 0, header.Height - 1, header.Width, header.Height - 1);
            if (Icon is not null)
            {
                e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                e.Graphics.DrawIcon(Icon, new Rectangle(20, 16, 44, 44));
            }
        };

        var headerTitle = new Label
        {
            Text = $"欢迎安装 CrossSVN v{version}",
            Font = new Font("Microsoft YaHei UI", 12F, FontStyle.Bold),
            ForeColor = Color.FromArgb(15, 23, 42),
            AutoSize = true,
            Location = new Point(76, 15),
            BackColor = Color.Transparent
        };
        var headerSub = new Label
        {
            Text = "现代化跨平台 SVN 客户端 · 内置全模态对比与三方冲突合并器",
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular),
            ForeColor = Color.FromArgb(100, 116, 139),
            AutoSize = true,
            Location = new Point(78, 43),
            BackColor = Color.Transparent
        };
        header.Controls.Add(headerTitle);
        header.Controls.Add(headerSub);

        // Bottom Action Bar
        var footer = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 56,
            BackColor = Color.FromArgb(241, 245, 249)
        };
        footer.Paint += (_, e) =>
        {
            using var pen = new Pen(Color.FromArgb(203, 213, 225), 1);
            e.Graphics.DrawLine(pen, 0, 0, footer.Width, 0);
        };

        _btnPrimary = new Button
        {
            Text = "立即安装(&I)",
            Size = new Size(116, 32),
            Location = new Point(380, 12),
            BackColor = Color.FromArgb(37, 99, 235),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand
        };
        _btnPrimary.FlatAppearance.BorderSize = 0;
        _btnPrimary.Click += OnPrimaryButtonClick;

        _btnCancel = new Button
        {
            Text = "取消(&C)",
            Size = new Size(96, 32),
            Location = new Point(506, 12),
            UseVisualStyleBackColor = true
        };
        _btnCancel.Click += (_, _) => Close();

        footer.Controls.Add(_btnPrimary);
        footer.Controls.Add(_btnCancel);

        // Page 0: Configuration
        _pageConfig = new Panel { Dock = DockStyle.Fill, Padding = new Padding(24, 18, 24, 12) };

        var lblDirHeader = new Label
        {
            Text = "目标安装文件夹（默认安装至当前用户目录，免管理员权限）：",
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold),
            ForeColor = Color.FromArgb(30, 41, 59),
            AutoSize = true,
            Location = new Point(24, 16)
        };

        var initialDir = !string.IsNullOrWhiteSpace(cliDefaults.TargetDirectory)
            ? cliDefaults.TargetDirectory!
            : SetupEngine.GetDefaultInstallDirectory();

        _dirBox = new TextBox
        {
            Text = initialDir,
            Location = new Point(24, 42),
            Size = new Size(468, 26)
        };
        _dirBox.TextChanged += (_, _) => UpdateDiskSpaceInfo();

        var btnBrowse = new Button
        {
            Text = "浏览(&B)...",
            Location = new Point(500, 40),
            Size = new Size(96, 27),
            UseVisualStyleBackColor = true
        };
        btnBrowse.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog
            {
                Description = "选择 CrossSVN 安装目录",
                SelectedPath = Directory.Exists(_dirBox.Text) ? _dirBox.Text : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            };
            if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
            {
                var chosen = dlg.SelectedPath;
                if (!chosen.EndsWith("CrossSVN", StringComparison.OrdinalIgnoreCase))
                    chosen = Path.Combine(chosen, Program.AppName);
                _dirBox.Text = chosen;
            }
        };

        _spaceLabel = new Label
        {
            AutoSize = true,
            ForeColor = Color.FromArgb(71, 85, 105),
            Location = new Point(24, 73)
        };

        var lblTasksHeader = new Label
        {
            Text = "选择附加安装选项：",
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold),
            ForeColor = Color.FromArgb(30, 41, 59),
            AutoSize = true,
            Location = new Point(24, 108)
        };

        _chkDesktop = new CheckBox
        {
            Text = "创建桌面快捷方式 (CrossSVN)",
            Checked = cliDefaults.CreateDesktopShortcut,
            AutoSize = true,
            Location = new Point(28, 132)
        };
        _chkStartMenu = new CheckBox
        {
            Text = "创建开始菜单快捷方式与卸载入口",
            Checked = cliDefaults.CreateStartMenuShortcut,
            AutoSize = true,
            Location = new Point(28, 157)
        };
        _chkExplorerMenu = new CheckBox
        {
            Text = "集成 Windows 资源管理器右键级联菜单「CrossSVN」及协议 (tsvncmd / xsvncmd)",
            Checked = cliDefaults.RegisterExplorerMenu,
            AutoSize = true,
            Location = new Point(28, 182)
        };
        bool hasTortoiseOverlays = SetupEngine.HasTortoiseSvnOverlays();
        _chkIconOverlays = new CheckBox
        {
            Text = hasTortoiseOverlays
                ? "启用文件状态角标 (检测到已装 TortoiseSVN，默认不勾选以防 Windows 15 槽位冲突闪烁)"
                : "启用受控文件/文件夹状态角标 (绿勾/红叹号，将请求管理员权限并刷新资源管理器)",
            Checked = cliDefaults.RegisterIconOverlays,
            AutoSize = true,
            Location = new Point(28, 207)
        };
        _chkUserPath = new CheckBox
        {
            Text = "将命令行工具加入当前用户 PATH 环境变量 (CrossSVN / xsubwcrev)",
            Checked = cliDefaults.AddToUserPath,
            AutoSize = true,
            Location = new Point(28, 232)
        };

        bool hasSvn = SetupEngine.IsSvnCliAvailable(out var svnVer);
        var envBanner = new Label
        {
            Text = hasSvn
                ? $"✓ 环境自检通过：已检测到本地 Subversion 命令行内核 (v{svnVer})，安装后可开箱即用。"
                : "ℹ 提示：当前 PATH 未检测到 svn.exe，安装后可在客户端「控制中心 -> 偏好设置」指定 SVN 程序路径。",
            ForeColor = hasSvn ? Color.FromArgb(21, 128, 61) : Color.FromArgb(180, 83, 9),
            BackColor = hasSvn ? Color.FromArgb(240, 253, 244) : Color.FromArgb(255, 251, 235),
            BorderStyle = BorderStyle.FixedSingle,
            Padding = new Padding(8, 6, 8, 6),
            Location = new Point(24, 260),
            Size = new Size(572, 40)
        };

        _pageConfig.Controls.AddRange(new Control[]
        {
            lblDirHeader, _dirBox, btnBrowse, _spaceLabel,
            lblTasksHeader, _chkDesktop, _chkStartMenu, _chkExplorerMenu, _chkIconOverlays, _chkUserPath, envBanner
        });

        // Page 1: Installing Progress
        _pageProgress = new Panel { Dock = DockStyle.Fill, Visible = false };
        _progressTitleLabel = new Label
        {
            Text = "正在安装 CrossSVN，请稍候...",
            Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Bold),
            ForeColor = Color.FromArgb(15, 23, 42),
            AutoSize = true,
            Location = new Point(24, 20)
        };
        _progressDetailLabel = new Label
        {
            Text = "准备释放程序文件...",
            ForeColor = Color.FromArgb(71, 85, 105),
            AutoSize = false,
            AutoEllipsis = true,
            Location = new Point(24, 46),
            Size = new Size(572, 22)
        };
        _progressBar = new ProgressBar
        {
            Location = new Point(24, 72),
            Size = new Size(572, 22),
            Minimum = 0,
            Maximum = 100
        };
        _logBox = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BackColor = Color.White,
            Font = new Font("Consolas", 8.5F),
            Location = new Point(24, 106),
            Size = new Size(572, 190)
        };
        _pageProgress.Controls.AddRange(new Control[] { _progressTitleLabel, _progressDetailLabel, _progressBar, _logBox });

        // Page 2: Finish
        _pageFinish = new Panel { Dock = DockStyle.Fill, Visible = false };
        var lblDoneTitle = new Label
        {
            Text = "✓ CrossSVN 已成功安装到您的计算机！",
            Font = new Font("Microsoft YaHei UI", 11F, FontStyle.Bold),
            ForeColor = Color.FromArgb(21, 128, 61),
            AutoSize = true,
            Location = new Point(24, 26)
        };
        _finishSummaryLabel = new Label
        {
            ForeColor = Color.FromArgb(51, 65, 85),
            Location = new Point(26, 64),
            Size = new Size(568, 120)
        };
        _chkLaunchNow = new CheckBox
        {
            Text = "立即启动 CrossSVN",
            Checked = true,
            Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Bold),
            AutoSize = true,
            Location = new Point(28, 200)
        };
        _pageFinish.Controls.AddRange(new Control[] { lblDoneTitle, _finishSummaryLabel, _chkLaunchNow });

        var bodyHost = new Panel { Dock = DockStyle.Fill };
        bodyHost.Controls.Add(_pageConfig);
        bodyHost.Controls.Add(_pageProgress);
        bodyHost.Controls.Add(_pageFinish);

        Controls.Add(bodyHost);
        Controls.Add(footer);
        Controls.Add(header);

        AcceptButton = _btnPrimary;
        UpdateDiskSpaceInfo();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_isInstalling)
        {
            e.Cancel = true;
            return;
        }
        base.OnFormClosing(e);
    }

    private void UpdateDiskSpaceInfo()
    {
        string reqMb = $"{_requiredBytes / (1024.0 * 1024.0):F1} MB";
        string freeInfo = string.Empty;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(_dirBox.Text.Trim()));
            if (!string.IsNullOrEmpty(root))
            {
                var drive = new DriveInfo(root!);
                if (drive.IsReady)
                    freeInfo = $"   |   当前磁盘可用空间: {drive.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0):F1} GB";
            }
        }
        catch { }

        _spaceLabel.Text = $"预计占用磁盘空间: 约 {reqMb}{freeInfo}";
    }

    private async void OnPrimaryButtonClick(object? sender, EventArgs e)
    {
        if (_step == 0)
        {
            var targetDir = _dirBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(targetDir))
            {
                MessageBox.Show(this, "请选择有效的安装目录。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (RequiresElevationForDirectory(targetDir))
            {
                var ask = MessageBox.Show(
                    this,
                    $"目标路径「{targetDir}」需要管理员权限写入。\n是否以管理员身份重新启动安装向导？",
                    "需要管理员权限",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);
                if (ask == DialogResult.Yes && TryRelaunchElevated(targetDir))
                {
                    Close();
                }
                return;
            }

            _step = 1;
            _isInstalling = true;
            _pageConfig.Visible = false;
            _pageProgress.Visible = true;
            _btnPrimary.Enabled = false;
            _btnCancel.Enabled = false;

            var plan = new InstallPlan
            {
                SelfExePath = _selfExePath,
                PayloadOffset = _payloadOffset,
                PayloadLength = _payloadLength,
                TargetDirectory = targetDir,
                CreateDesktopShortcut = _chkDesktop.Checked,
                CreateStartMenuShortcut = _chkStartMenu.Checked,
                RegisterExplorerMenu = _chkExplorerMenu.Checked,
                RegisterIconOverlays = _chkIconOverlays.Checked,
                AddToUserPath = _chkUserPath.Checked
            };

            int lastLoggedMilestone = -1;
            var prog = new Progress<InstallProgressReport>(r =>
            {
                _progressBar.Value = Math.Max(0, Math.Min(100, r.Percent));
                _progressDetailLabel.Text = r.StatusText;
                if (r.Percent >= 84 || r.Percent <= 6 || r.Percent / 15 != lastLoggedMilestone)
                {
                    lastLoggedMilestone = r.Percent / 15;
                    _logBox.AppendText($"[{r.Percent,3}%] {r.StatusText}{Environment.NewLine}");
                }
            });

            try
            {
                await Task.Run(() => SetupEngine.RunInstall(plan, prog));
                _isInstalling = false;
                _step = 2;

                _pageProgress.Visible = false;
                _pageFinish.Visible = true;
                _finishSummaryLabel.Text =
                    $"安装目录：{Path.GetFullPath(targetDir)}{Environment.NewLine}{Environment.NewLine}" +
                    "• 您现在可以在任意文件夹或文件上点击右键 ->「CrossSVN」使用全部 SVN 功能；" + Environment.NewLine +
                    "• 也可以随时在「Windows 设置 -> 应用 -> 已安装的应用」中管理或卸载 CrossSVN。";

                _btnPrimary.Text = "完成(&F)";
                _btnPrimary.Enabled = true;
                _btnCancel.Visible = false;
                _btnPrimary.Location = new Point(486, 12);
                _btnPrimary.Focus();
            }
            catch (Exception ex)
            {
                _isInstalling = false;
                _step = 0;
                _pageProgress.Visible = false;
                _pageConfig.Visible = true;
                _btnPrimary.Enabled = true;
                _btnCancel.Enabled = true;
                MessageBox.Show(this, $"安装过程中发生错误：\n{ex.Message}", "安装失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        else if (_step == 2)
        {
            if (_chkLaunchNow.Checked)
            {
                var guiExe = Path.Combine(Path.GetFullPath(_dirBox.Text.Trim()), Program.AppExeName);
                if (File.Exists(guiExe))
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo(guiExe)
                        {
                            UseShellExecute = true,
                            WorkingDirectory = Path.GetDirectoryName(guiExe) ?? Environment.CurrentDirectory
                        });
                    }
                    catch { }
                }
            }
            Close();
        }
    }

    private static bool RequiresElevationForDirectory(string targetDir)
    {
        try
        {
            var probeDir = Path.GetFullPath(targetDir);
            while (!string.IsNullOrEmpty(probeDir) && !Directory.Exists(probeDir))
                probeDir = Path.GetDirectoryName(probeDir);

            if (string.IsNullOrEmpty(probeDir)) return false;

            var testFile = Path.Combine(probeDir, $".xsvn_perm_{Guid.NewGuid():N}.tmp");
            using (File.Create(testFile)) { }
            File.Delete(testFile);
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool TryRelaunchElevated(string targetDir)
    {
        try
        {
            var argBuilder = new StringBuilder();
            argBuilder.Append($"--dir=\"{targetDir}\"");
            if (!_chkDesktop.Checked) argBuilder.Append(" --no-desktop");
            if (!_chkStartMenu.Checked) argBuilder.Append(" --no-startmenu");
            if (!_chkExplorerMenu.Checked) argBuilder.Append(" --no-menu");
            if (!_chkIconOverlays.Checked) argBuilder.Append(" --no-overlays");
            if (!_chkUserPath.Checked) argBuilder.Append(" --no-path");

            Process.Start(new ProcessStartInfo(_selfExePath, argBuilder.ToString())
            {
                UseShellExecute = true,
                Verb = "runas"
            });
            return true;
        }
        catch
        {
            return false;
        }
    }
}

internal sealed class UninstallForm : Form
{
    private readonly string _installDir;
    private readonly Label _statusLabel;
    private readonly ProgressBar _progressBar;
    private readonly Button _btnUninstall;
    private readonly Button _btnClose;
    private bool _running;
    private bool _done;

    public UninstallForm(string installDir)
    {
        _installDir = installDir;
        Text = "卸载 CrossSVN";
        Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(500, 230);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.White;

        try
        {
            var selfPath = Process.GetCurrentProcess().MainModule?.FileName ?? Assembly.GetExecutingAssembly().Location;
            Icon = Icon.ExtractAssociatedIcon(selfPath);
        }
        catch { }

        var titleLabel = new Label
        {
            Text = "卸载 CrossSVN",
            Font = new Font("Microsoft YaHei UI", 11.5F, FontStyle.Bold),
            ForeColor = Color.FromArgb(15, 23, 42),
            AutoSize = true,
            Location = new Point(24, 20)
        };

        _statusLabel = new Label
        {
            Text = $"即将从以下目录卸载 CrossSVN，并清理资源管理器右键菜单与快捷方式：\n{_installDir}\n（您的工作副本与 ~/.crosssvn 个人配置不会被删除）",
            ForeColor = Color.FromArgb(51, 65, 85),
            Location = new Point(24, 54),
            Size = new Size(452, 64)
        };

        _progressBar = new ProgressBar
        {
            Location = new Point(24, 128),
            Size = new Size(452, 20),
            Visible = false
        };

        _btnUninstall = new Button
        {
            Text = "确认卸载(&U)",
            Location = new Point(268, 174),
            Size = new Size(106, 32),
            BackColor = Color.FromArgb(220, 38, 38),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat
        };
        _btnUninstall.FlatAppearance.BorderSize = 0;
        _btnUninstall.Click += OnUninstallClick;

        _btnClose = new Button
        {
            Text = "取消",
            Location = new Point(384, 174),
            Size = new Size(92, 32),
            UseVisualStyleBackColor = true
        };
        _btnClose.Click += (_, _) => Close();

        Controls.AddRange(new Control[] { titleLabel, _statusLabel, _progressBar, _btnUninstall, _btnClose });
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_running) e.Cancel = true;
        base.OnFormClosing(e);
    }

    private async void OnUninstallClick(object? sender, EventArgs e)
    {
        if (_done)
        {
            Close();
            return;
        }

        _running = true;
        _btnUninstall.Enabled = false;
        _btnClose.Enabled = false;
        _progressBar.Visible = true;

        var prog = new Progress<InstallProgressReport>(r =>
        {
            _progressBar.Value = Math.Max(0, Math.Min(100, r.Percent));
            _statusLabel.Text = r.StatusText;
        });

        try
        {
            await Task.Run(() => SetupEngine.RunUninstall(_installDir, prog));
            _running = false;
            _done = true;
            _statusLabel.Text = "✓ CrossSVN 已从您的计算机成功卸载。";
            _btnUninstall.Text = "完成";
            _btnUninstall.BackColor = Color.FromArgb(37, 99, 235);
            _btnUninstall.Enabled = true;
            _btnClose.Visible = false;
            _btnUninstall.Location = new Point(384, 174);
        }
        catch (Exception ex)
        {
            _running = false;
            _btnUninstall.Enabled = true;
            _btnClose.Enabled = true;
            MessageBox.Show(this, $"卸载过程中发生错误：\n{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
