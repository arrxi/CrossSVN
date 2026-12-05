using System.Runtime.InteropServices;
using CrossSvn.Core.Cache;
using CrossSvn.Core.Configuration;
using CrossSvn.Core.Engine;
using CrossSvn.Core.Ipc;
using CrossSvn.Core.Platform;

[DllImport("kernel32.dll")]
static extern bool FreeConsole();

if (args.Length > 0 && args[0] == "--install-menu")
{
    var targetExe = args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal) ? args[1] : null;
    bool startDaemon = !args.Any(a => string.Equals(a, "--no-daemon", StringComparison.OrdinalIgnoreCase));
    Console.WriteLine(ShellIntegrationInstaller.InstallCurrentUserContextMenu(targetExe, startDaemon: startDaemon));
    return;
}

if (args.Length > 0 && args[0] == "--uninstall-menu")
{
    Console.WriteLine(ShellIntegrationInstaller.UninstallCurrentUserContextMenu());
    return;
}

if (args.Length > 0 && args[0] == "--install-overlays")
{
    var targetDir = args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal) ? args[1] : null;
    bool restartExp = args.Any(a => string.Equals(a, "--restart-explorer", StringComparison.OrdinalIgnoreCase));
    bool startDaemon = !args.Any(a => string.Equals(a, "--no-daemon", StringComparison.OrdinalIgnoreCase));
    Console.WriteLine(ShellIntegrationInstaller.InstallIconOverlays(targetDir, allowElevationPrompt: false, restartExplorer: restartExp, startDaemon: startDaemon));
    return;
}

if (args.Length > 0 && args[0] == "--uninstall-overlays")
{
    var targetDir = args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal) ? args[1] : null;
    bool restartExp = args.Any(a => string.Equals(a, "--restart-explorer", StringComparison.OrdinalIgnoreCase));
    Console.WriteLine(ShellIntegrationInstaller.UninstallIconOverlays(targetDir, allowElevationPrompt: false, restartExplorer: restartExp));
    return;
}

bool isBackground = args.Any(a => string.Equals(a, "--background", StringComparison.OrdinalIgnoreCase));
if (isBackground && RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
{
    try { FreeConsole(); } catch { }
}

// Enforce per-user single-instance daemon so auto-wakeups never spawn duplicate daemons
var mutexName = $"Local\\CrossSvn_Daemon_Singleton_{Environment.UserName}";
using var singleInstanceMutex = new Mutex(initiallyOwned: true, mutexName, out bool createdNew);
if (!createdNew)
{
    if (!isBackground)
        Console.WriteLine("[CrossSVN CacheDaemon] 守护进程已在后台运行中，无需重复启动。");
    return;
}

var config = new ClientConfigService();
var svn = new SvnClientService(config);
using var cache = new SqliteCacheService();
await using var daemon = new CacheDaemonServer(config, svn, cache);

using var shutdownCts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    shutdownCts.Cancel();
};

string? wakeupPath = null;
for (int i = 0; i < args.Length - 1; i++)
{
    if (string.Equals(args[i], "--wakeup-path", StringComparison.OrdinalIgnoreCase))
    {
        wakeupPath = args[i + 1];
        break;
    }
}

var startupDaemonExe = Environment.ProcessPath ?? Path.Combine(
    AppContext.BaseDirectory,
    RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "xsvn-daemon.exe" : "xsvn-daemon");

if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
    ShellIntegrationInstaller.IsUnixInstallRemovedOrTrashed(startupDaemonExe))
{
    ShellIntegrationInstaller.CleanupOrphanedUnixUserArtifacts();
    return;
}

daemon.Start();
if (!string.IsNullOrWhiteSpace(wakeupPath))
{
    daemon.SeedAndNotifyWakeupPath(wakeupPath);
}
if (!isBackground)
{
    Console.WriteLine($"[CrossSVN CacheDaemon] 已启动。监控工作副本数: {config.Current.WorkingCopies.Count}，运行模式: {config.Current.CacheMode}");
}

if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
{
    _ = Task.Run(async () =>
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            while (await timer.WaitForNextTickAsync(shutdownCts.Token).ConfigureAwait(false))
            {
                if (ShellIntegrationInstaller.IsUnixInstallRemovedOrTrashed(startupDaemonExe))
                {
                    ShellIntegrationInstaller.CleanupOrphanedUnixUserArtifacts();
                    shutdownCts.Cancel();
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    });
}

try
{
    await Task.Delay(Timeout.Infinite, shutdownCts.Token);
}
catch (OperationCanceledException)
{
    if (!isBackground)
        Console.WriteLine("[CrossSVN CacheDaemon] 正在安全退出...");
}
