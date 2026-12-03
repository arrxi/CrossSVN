using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CrossSvn.Core.Cache;
using CrossSvn.Core.Configuration;
using CrossSvn.Core.Engine;
using CrossSvn.Core.Models;

namespace CrossSvn.Core.Ipc;

/// <summary>
/// Implements the 5 async IPC messages defined in PRD Section 6 (`ObserveDirectory`, `RequestBadges`, `PushBadges`, `BuildContextMenu`, `OpenDialog`).
/// </summary>
public sealed class IpcEnvelope
{
    [JsonPropertyName("method")]
    public string? Method { get; set; }

    [JsonPropertyName("event")]
    public string? Event { get; set; }

    [JsonPropertyName("params")]
    public IpcRequestParams? Params { get; set; }

    [JsonPropertyName("badges")]
    public Dictionary<string, string>? Badges { get; set; }

    [JsonPropertyName("top_items")]
    public List<string>? TopItems { get; set; }

    [JsonPropertyName("submenu_items")]
    public List<string>? SubmenuItems { get; set; }

    [JsonPropertyName("top_menu")]
    public List<IpcMenuItemDto>? TopMenu { get; set; }

    [JsonPropertyName("sub_menu")]
    public List<IpcMenuItemDto>? SubMenu { get; set; }

    [JsonPropertyName("ok")]
    public bool? Ok { get; set; }
}

public sealed class IpcMenuItemDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("icon")]
    public string Icon { get; set; } = string.Empty;
}

public sealed class IpcRequestParams
{
    [JsonPropertyName("dir")]
    public string? Dir { get; set; }

    [JsonPropertyName("active")]
    public bool Active { get; set; } = true;

    [JsonPropertyName("paths")]
    public List<string>? Paths { get; set; }

    [JsonPropertyName("selected_paths")]
    public List<string>? SelectedPaths { get; set; }

    [JsonPropertyName("source")]
    public string? Source { get; set; }

    [JsonPropertyName("platform")]
    public string? Platform { get; set; }

    [JsonPropertyName("command")]
    public string? Command { get; set; }

    [JsonPropertyName("extra")]
    public Dictionary<string, string>? Extra { get; set; }
}

public static class IpcEndpointLocator
{
    public static string GetWindowsPipeName(string? customName = null)
        => customName ?? $"CrossSvn_Ipc_{Environment.UserName}";

    public static string GetUnixSocketPath(string? customSocketPath = null)
    {
        if (!string.IsNullOrEmpty(customSocketPath)) return customSocketPath;
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".crosssvn",
            "ipc.sock");
    }

    public static string GetMacOsLoopbackPortFilePath(string? customSocketPath = null)
    {
        if (!string.IsNullOrEmpty(customSocketPath))
            return customSocketPath + ".port";
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".crosssvn",
            "ipc.port");
    }
}

/// <summary>
/// Background `CacheDaemon` server hosting local Named Pipe (Windows) or Unix Domain Socket (macOS/Linux)
/// + incremental FileSystemWatcher status tree refresh.
/// </summary>
public sealed class CacheDaemonServer : IAsyncDisposable
{
    public const int PipeListenerConcurrency = 12;

    private readonly ClientConfigService _config;
    private readonly SvnClientService _svn;
    private readonly SqliteCacheService _cache;
    private readonly string? _customEndpoint;
    private readonly ConcurrentDictionary<string, SvnBadgeState> _hotBadgeMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _readyWcRoots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _seedingWcRoots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _pendingObservedDirsByRoot = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _wcRefreshLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _wcPendingRerun = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _nonWcDirCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, FileSystemWatcher> _watchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _debounceTimers = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _cts;
    private Task? _acceptLoopTask;

    private const int SHCNE_UPDATEITEM = 0x00002000;
    private const int SHCNE_UPDATEDIR = 0x00001000;
    private const uint SHCNF_PATHW = 0x0005;
    private const uint SHCNF_FLUSHNOWAIT = 0x2000;
    private const string MacOsBadgeUpdatedNotifyName = "io.crosssvn.badges.updated";
    private static int _macNotifyPending;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, string dwItem1, IntPtr dwItem2);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "notify_post")]
    private static extern uint MacOsNotifyPost([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    private static void NotifyMacOsFinderSyncBadgesUpdated()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            return;

        if (Interlocked.Exchange(ref _macNotifyPending, 1) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(50).ConfigureAwait(false);
                Interlocked.Exchange(ref _macNotifyPending, 0);
                MacOsNotifyPost(MacOsBadgeUpdatedNotifyName);
            }
            catch
            {
                Interlocked.Exchange(ref _macNotifyPending, 0);
            }
        });
    }

    public Action<string, IReadOnlyList<string>>? DialogLaunchHandler { get; set; }

    public CacheDaemonServer(
        ClientConfigService config,
        SvnClientService svn,
        SqliteCacheService cache,
        string? customEndpoint = null)
    {
        _config = config;
        _svn = svn;
        _cache = cache;
        _customEndpoint = customEndpoint;
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _cache.PruneInvalidWorkingCopyRoots();

        foreach (var wc in _config.Current.WorkingCopies)
        {
            if (TryResolveActualWcRoot(wc.Path, out var actualRoot))
                StartBackgroundWorkingCopySeed(actualRoot);
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            _acceptLoopTask = RunNamedPipeServerLoopAsync(_cts.Token);
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            _acceptLoopTask = Task.WhenAll(
                RunUnixSocketServerLoopAsync(_cts.Token),
                RunMacOsLoopbackTcpServerLoopAsync(_cts.Token));
        }
        else
        {
            _acceptLoopTask = RunUnixSocketServerLoopAsync(_cts.Token);
        }
    }

    public void SeedAndNotifyWakeupPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return;
        try
        {
            var normP = NormalizeKey(rawPath);
            if (TryFindWorkingCopyRootFast(normP, out var wcRoot))
            {
                RecordObservedDirectory(wcRoot, normP);
                StartBackgroundWorkingCopySeed(wcRoot);
                NotifyObservedDirectoriesUpdated(wcRoot, clearObserved: false);
            }
        }
        catch
        {
        }
    }

    public async Task RegisterAndRefreshWorkingCopyAsync(string wcRootPath)
    {
        if (!TryResolveActualWcRoot(wcRootPath, out var fullRoot))
            return;

        if (_config.Current.CacheMode == CacheRunMode.RealtimeDaemon && !_watchers.ContainsKey(fullRoot))
        {
            try
            {
                var watcher = new FileSystemWatcher(fullRoot)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    EnableRaisingEvents = true
                };
                watcher.Changed += (_, e) => ScheduleIncrementalRefresh(fullRoot, e.FullPath);
                watcher.Created += (_, e) => ScheduleIncrementalRefresh(fullRoot, e.FullPath);
                watcher.Deleted += (_, e) => ScheduleIncrementalRefresh(fullRoot, e.FullPath);
                watcher.Renamed += (_, e) => ScheduleIncrementalRefresh(fullRoot, e.FullPath);
                _watchers[fullRoot] = watcher;
            }
            catch
            {
                // Ignore if directory has restricted permissions.
            }
        }

        await RefreshWorkingCopyCacheAsync(fullRoot);
    }

    public async Task RefreshWorkingCopyCacheAsync(string wcRootPath)
    {
        if (_config.Current.CacheMode == CacheRunMode.BadgesDisabled) return;
        if (!TryResolveActualWcRoot(wcRootPath, out var normRoot)) return;

        var sem = _wcRefreshLocks.GetOrAdd(normRoot, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync();
        try
        {
            for (int pass = 0; pass < 2; pass++)
            {
                _wcPendingRerun.TryRemove(normRoot, out _);

                var entries = await _svn.GetStatusAsync(normRoot, includeUnversioned: false);
                var map = _cache.UpdateWorkingCopyBadges(normRoot, entries);

                var changedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var rootPrefix = normRoot + Path.DirectorySeparatorChar;

                // Remove stale entries under this WC root that were reverted/untracked since previous scan
                foreach (var (existingKey, prevState) in _hotBadgeMap)
                {
                    if ((string.Equals(existingKey, normRoot, StringComparison.OrdinalIgnoreCase) ||
                         existingKey.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) &&
                        !map.ContainsKey(existingKey))
                    {
                        if (_hotBadgeMap.TryRemove(existingKey, out _) && prevState != SvnBadgeState.None)
                            changedPaths.Add(existingKey);
                    }
                }

                foreach (var (path, badge) in map)
                {
                    var key = NormalizeKey(path);
                    if (!_hotBadgeMap.TryGetValue(key, out var prev) || prev != badge)
                    {
                        _hotBadgeMap[key] = badge;
                        changedPaths.Add(key);
                    }
                }

                _readyWcRoots[normRoot] = 1;

                if (changedPaths.Count > 0)
                    NotifyShellPathsChanged(normRoot, changedPaths);

                if (!_wcPendingRerun.ContainsKey(normRoot))
                    break;
            }
        }
        catch
        {
            // Keep stale badges rather than crashing daemon.
        }
        finally
        {
            sem.Release();
        }
    }

    private void RecordObservedDirectory(string wcRoot, string normItemPath)
    {
        try
        {
            var dirs = _pendingObservedDirsByRoot.GetOrAdd(wcRoot, _ => new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase));
            if (Directory.Exists(normItemPath))
                dirs[normItemPath] = 1;

            var parent = Path.GetDirectoryName(normItemPath);
            if (!string.IsNullOrEmpty(parent) &&
                (string.Equals(parent, wcRoot, StringComparison.OrdinalIgnoreCase) ||
                 parent.StartsWith(wcRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            {
                dirs[NormalizeKey(parent)] = 1;
            }
        }
        catch
        {
        }
    }

    private void NotifyObservedDirectoriesUpdated(string normRoot, bool clearObserved)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            if (clearObserved)
                _pendingObservedDirsByRoot.TryRemove(normRoot, out _);
            NotifyMacOsFinderSyncBadgesUpdated();
            return;
        }
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
        try
        {
            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { normRoot };
            if (clearObserved)
            {
                if (_pendingObservedDirsByRoot.TryRemove(normRoot, out var removed))
                {
                    foreach (var d in removed.Keys)
                        targets.Add(d);
                }
            }
            else if (_pendingObservedDirsByRoot.TryGetValue(normRoot, out var active))
            {
                foreach (var d in active.Keys)
                    targets.Add(d);
            }

            foreach (var dir in targets)
            {
                SHChangeNotify(SHCNE_UPDATEITEM, SHCNF_PATHW | SHCNF_FLUSHNOWAIT, dir, IntPtr.Zero);
                SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_PATHW | SHCNF_FLUSHNOWAIT, dir, IntPtr.Zero);
            }

            // Schedule a single post-TTL repaint so any item queried within CrossSvnShellExt's 60ms burst window refreshes cleanly
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(110);
                    foreach (var dir in targets)
                    {
                        SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_PATHW | SHCNF_FLUSHNOWAIT, dir, IntPtr.Zero);
                    }
                }
                catch
                {
                }
            });
        }
        catch
        {
        }
    }

    private static void NotifyShellPathsChanged(string normRoot, HashSet<string> changedPaths)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            NotifyMacOsFinderSyncBadgesUpdated();
            return;
        }
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
        try
        {
            if (changedPaths.Count > 32)
            {
                // SHCNE_UPDATEDIR is non-recursive in Win32 Shell! Notify distinct changed subdirectories too.
                var parentDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { normRoot };
                foreach (var p in changedPaths)
                {
                    var dir = Directory.Exists(p) ? p : Path.GetDirectoryName(p);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        parentDirs.Add(dir);
                        if (parentDirs.Count >= 24)
                            break;
                    }
                }

                foreach (var d in parentDirs)
                {
                    SHChangeNotify(SHCNE_UPDATEITEM, SHCNF_PATHW | SHCNF_FLUSHNOWAIT, d, IntPtr.Zero);
                    SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_PATHW | SHCNF_FLUSHNOWAIT, d, IntPtr.Zero);
                }
                return;
            }

            foreach (var p in changedPaths)
            {
                // Always emit SHCNE_UPDATEITEM so a folder's own icon in its parent view repaints,
                // plus SHCNE_UPDATEDIR when p is a directory so children inside p repaint.
                SHChangeNotify(SHCNE_UPDATEITEM, SHCNF_PATHW | SHCNF_FLUSHNOWAIT, p, IntPtr.Zero);
                if (Directory.Exists(p))
                {
                    SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_PATHW | SHCNF_FLUSHNOWAIT, p, IntPtr.Zero);
                }
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// Asynchronously seeds a newly discovered SVN working copy on a background thread so Explorer IPC
    /// queries never stall on disk/SQLite scans (NFR #1: &lt; 1ms IPC response). Fires <c>SHChangeNotify</c>
    /// immediately once baseline <c>.svn/wc.db</c> seeding completes, then runs incremental <c>svn status</c>.
    /// </summary>
    private void StartBackgroundWorkingCopySeed(string wcRoot)
    {
        if (!TryResolveActualWcRoot(wcRoot, out var actualRoot))
            return;
        wcRoot = actualRoot;

        if (_readyWcRoots.ContainsKey(wcRoot) || !_seedingWcRoots.TryAdd(wcRoot, 1))
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                var fastMap = SqliteCacheService.ScanWcDbTrackedNodesFast(wcRoot);
                foreach (var (path, state) in fastMap)
                    _hotBadgeMap.TryAdd(NormalizeKey(path), state);

                _readyWcRoots[wcRoot] = 1;
                NotifyObservedDirectoriesUpdated(wcRoot, clearObserved: false);

                try { _config.RegisterWorkingCopy(wcRoot); } catch { }
                await RegisterAndRefreshWorkingCopyAsync(wcRoot);
                NotifyObservedDirectoriesUpdated(wcRoot, clearObserved: true);
            }
            catch
            {
            }
            finally
            {
                _seedingWcRoots.TryRemove(wcRoot, out _);
            }
        });
    }

    /// <summary>
    /// Walks upward from <paramref name="candidatePath"/> to locate the nearest enclosing SVN working copy root
    /// containing <c>.svn/wc.db</c>. Returns <c>false</c> for non-working-copy directories so ancestor paths
    /// (e.g. <c>$HOME</c>) or subdirectories can never wipe or shadow real working copies.
    /// </summary>
    public static bool TryResolveActualWcRoot(string? candidatePath, out string wcRoot)
    {
        wcRoot = string.Empty;
        if (string.IsNullOrWhiteSpace(candidatePath))
            return false;

        try
        {
            var cur = NormalizeKey(candidatePath);
            if (File.Exists(cur))
                cur = Path.GetDirectoryName(cur) ?? string.Empty;

            while (!string.IsNullOrEmpty(cur))
            {
                if (File.Exists(Path.Combine(cur, ".svn", "wc.db")))
                {
                    wcRoot = NormalizeKey(cur);
                    return true;
                }

                var parent = Path.GetDirectoryName(cur);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase))
                    break;
                cur = parent;
            }
        }
        catch
        {
        }

        return false;
    }

    private bool TryFindWorkingCopyRootFast(string rawPath, out string wcRoot)
    {
        wcRoot = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath)) return false;

        try
        {
            var cur = NormalizeKey(rawPath);
            // Fast path: match the most specific (longest) known ready or seeding WC root
            string? bestKnown = null;
            foreach (var known in _readyWcRoots.Keys)
            {
                if ((string.Equals(cur, known, StringComparison.OrdinalIgnoreCase) ||
                     cur.StartsWith(known + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) &&
                    (bestKnown is null || known.Length > bestKnown.Length))
                {
                    bestKnown = known;
                }
            }
            foreach (var seeding in _seedingWcRoots.Keys)
            {
                if ((string.Equals(cur, seeding, StringComparison.OrdinalIgnoreCase) ||
                     cur.StartsWith(seeding + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) &&
                    (bestKnown is null || seeding.Length > bestKnown.Length))
                {
                    bestKnown = seeding;
                }
            }
            if (!string.IsNullOrEmpty(bestKnown))
            {
                wcRoot = bestKnown;
                return true;
            }

            var probe = File.Exists(cur) ? Path.GetDirectoryName(cur) : cur;
            var now = DateTimeOffset.UtcNow;
            if (!string.IsNullOrEmpty(probe) &&
                _nonWcDirCache.TryGetValue(probe, out var exp) &&
                exp > now)
            {
                return false;
            }

            if (TryResolveActualWcRoot(probe, out var discoveredRoot))
            {
                wcRoot = discoveredRoot;
                return true;
            }

            if (!string.IsNullOrEmpty(probe))
                _nonWcDirCache[probe] = now.AddSeconds(12);
        }
        catch
        {
        }
        return false;
    }

    /// <summary>
    /// Filters out <c>.svn</c> internal WAL, journal, lock, pristine, and temp churn so <c>svn status</c>
    /// or TortoiseSVN <c>TSVNCache.exe</c> reads never trigger recursive <see cref="FileSystemWatcher"/> storms.
    /// </summary>
    public static bool ShouldIgnoreWatcherPath(string changedPath)
    {
        if (string.IsNullOrWhiteSpace(changedPath))
            return true;

        ReadOnlySpan<char> span = changedPath.AsSpan();
        int svnIdx = span.IndexOf(".svn", StringComparison.OrdinalIgnoreCase);
        while (svnIdx >= 0)
        {
            bool validStart = svnIdx == 0 || span[svnIdx - 1] is '\\' or '/';
            int afterIdx = svnIdx + 4;
            bool validEnd = afterIdx == span.Length || span[afterIdx] is '\\' or '/';
            if (validStart && validEnd)
            {
                if (afterIdx == span.Length)
                    return true;

                var tail = span[(afterIdx + 1)..];
                // Only settle events on `.svn/wc.db` itself represent committed WC metadata changes;
                // ignore tmp/, pristine/, wc.db-wal, wc.db-shm, wc.db-journal, lock, etc.
                return !tail.Equals("wc.db", StringComparison.OrdinalIgnoreCase);
            }

            var rest = span[(svnIdx + 4)..];
            int relNext = rest.IndexOf(".svn", StringComparison.OrdinalIgnoreCase);
            svnIdx = relNext >= 0 ? svnIdx + 4 + relNext : -1;
        }

        return false;
    }

    private void ScheduleIncrementalRefresh(string wcRoot, string changedPath)
    {
        if (ShouldIgnoreWatcherPath(changedPath))
            return;

        var normRoot = NormalizeKey(wcRoot);
        if (_debounceTimers.TryRemove(normRoot, out var prevCts))
        {
            prevCts.Cancel();
            prevCts.Dispose();
        }

        var nextCts = new CancellationTokenSource();
        _debounceTimers[normRoot] = nextCts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(350, nextCts.Token);
                if (_wcRefreshLocks.TryGetValue(normRoot, out var sem) && sem.CurrentCount == 0)
                {
                    // Coalesce into the currently running refresh loop instead of stacking parallel svn.exe processes
                    _wcPendingRerun[normRoot] = 1;
                    return;
                }
                await RefreshWorkingCopyCacheAsync(wcRoot);
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private Task RunNamedPipeServerLoopAsync(CancellationToken ct)
    {
        var pipeName = IpcEndpointLocator.GetWindowsPipeName(_customEndpoint);
        var workers = new Task[PipeListenerConcurrency];
        for (int i = 0; i < PipeListenerConcurrency; i++)
            workers[i] = RunSinglePipeAcceptWorkerAsync(pipeName, ct);
        return Task.WhenAll(workers);
    }

    private async Task RunSinglePipeAcceptWorkerAsync(string pipeName, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var serverStream = new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);

            try
            {
                await serverStream.WaitForConnectionAsync(ct);
                _ = HandleClientStreamAsync(serverStream, ct);
            }
            catch (OperationCanceledException)
            {
                await serverStream.DisposeAsync();
                break;
            }
            catch
            {
                await serverStream.DisposeAsync();
                try { await Task.Delay(25, ct); } catch { break; }
            }
        }
    }

    private async Task RunUnixSocketServerLoopAsync(CancellationToken ct)
    {
        var sockPath = IpcEndpointLocator.GetUnixSocketPath(_customEndpoint);
        Directory.CreateDirectory(Path.GetDirectoryName(sockPath)!);
        if (File.Exists(sockPath)) File.Delete(sockPath);

        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(sockPath));
        listener.Listen(32);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var clientSock = await listener.AcceptAsync(ct);
                var netStream = new NetworkStream(clientSock, ownsSocket: true);
                _ = HandleClientStreamAsync(netStream, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Loopback-only TCP bridge (`127.0.0.1:0` -> `~/.crosssvn/ipc.port`) for macOS App-Sandboxed
    /// `CrossSvnFinderSync.appex` (`com.apple.security.network.client`), which cannot connect to
    /// Unix Domain Sockets outside its sandbox container.
    /// </summary>
    private async Task RunMacOsLoopbackTcpServerLoopAsync(CancellationToken ct)
    {
        var portFile = IpcEndpointLocator.GetMacOsLoopbackPortFilePath(_customEndpoint);
        Directory.CreateDirectory(Path.GetDirectoryName(portFile)!);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            listener.Start(32);
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            File.WriteAllText(portFile, port.ToString(), new UTF8Encoding(false));
            try
            {
                if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    File.SetUnixFileMode(portFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch
            {
            }

            // Wake any already-running FinderSync extension so it picks up the fresh port immediately
            NotifyMacOsFinderSyncBadgesUpdated();

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var client = await listener.AcceptTcpClientAsync(ct);
                    client.NoDelay = true;
                    _ = HandleClientStreamAsync(client.GetStream(), ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    try { await Task.Delay(25, ct); } catch { break; }
                }
            }
        }
        finally
        {
            try { listener.Stop(); } catch { }
            try { if (File.Exists(portFile)) File.Delete(portFile); } catch { }
        }
    }

    private static readonly JsonSerializerOptions DaemonJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private async Task HandleClientStreamAsync(Stream stream, CancellationToken ct)
    {
        await using (stream)
        using (var reader = new StreamReader(stream, new UTF8Encoding(false), leaveOpen: true))
        await using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true })
        {
            string? line;
            while (!ct.IsCancellationRequested && (line = await reader.ReadLineAsync(ct)) is not null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                IpcEnvelope? req;
                try { req = JsonSerializer.Deserialize<IpcEnvelope>(line); }
                catch { continue; }
                if (req is null) continue;

                var resp = ProcessMessage(req);
                if (resp is not null)
                {
                    var outJson = JsonSerializer.Serialize(resp, DaemonJsonOptions);
                    await writer.WriteLineAsync(outJson);
                }
            }
        }
    }

    public IpcEnvelope? ProcessMessage(IpcEnvelope req)
    {
        var kind = req.Method ?? req.Event ?? string.Empty;

        switch (kind)
        {
            case "ObserveDirectory":
                if (!string.IsNullOrEmpty(req.Params?.Dir) && req.Params.Active &&
                    TryResolveActualWcRoot(req.Params.Dir, out var observedWcRoot))
                {
                    if (!_readyWcRoots.ContainsKey(observedWcRoot))
                        StartBackgroundWorkingCopySeed(observedWcRoot);
                    else
                        _ = RegisterAndRefreshWorkingCopyAsync(observedWcRoot);
                }
                return new IpcEnvelope { Event = "AckObserve", Ok = true };

            case "RequestBadges":
            case "GetBadges":
                var paths = req.Params?.Paths ?? [];
                var outBadges = new Dictionary<string, string>(paths.Count);
                if (_config.Current.CacheMode != CacheRunMode.BadgesDisabled)
                {
                    foreach (var p in paths)
                    {
                        var normP = NormalizeKey(p);
                        if (_hotBadgeMap.TryGetValue(normP, out var hot) && hot != SvnBadgeState.None)
                        {
                            if (_seedingWcRoots.Count > 0 && TryFindWorkingCopyRootFast(normP, out var activeRoot) && _seedingWcRoots.ContainsKey(activeRoot))
                            {
                                RecordObservedDirectory(activeRoot, normP);
                            }
                            outBadges[p] = FormatBadgeCode(hot);
                            continue;
                        }

                        if (TryFindWorkingCopyRootFast(normP, out var wcRoot))
                        {
                            if (_seedingWcRoots.ContainsKey(wcRoot) || !_readyWcRoots.ContainsKey(wcRoot))
                                RecordObservedDirectory(wcRoot, normP);

                            if (!_readyWcRoots.ContainsKey(wcRoot))
                            {
                                // Non-blocking cold WC discovery: return PENDING immediately (< 0.2ms) while background task seeds wc.db
                                StartBackgroundWorkingCopySeed(wcRoot);
                                outBadges[p] = "PENDING";
                            }
                            // Else: WC is already seeded in RAM and path is absent from _hotBadgeMap -> unversioned/ignored (NONE, zero SQLite disk I/O)
                        }
                    }
                }
                return new IpcEnvelope
                {
                    Event = "PushBadges",
                    Badges = outBadges
                };

            case "BuildContextMenu":
                var selected = req.Params?.SelectedPaths ?? [];
                return BuildDynamicContextMenu(selected);

            case "OpenDialog":
                var cmd = req.Params?.Command ?? "dashboard";
                var dlgPaths = req.Params?.Paths ?? [];
                if (DialogLaunchHandler is not null)
                {
                    DialogLaunchHandler(cmd, dlgPaths);
                }
                else
                {
                    SpawnGuiProcess(cmd, dlgPaths);
                }
                return new IpcEnvelope { Ok = true };

            default:
                return new IpcEnvelope { Ok = false };
        }
    }

    private sealed record ContextMenuSpec(string Id, string ZhCn, string ZhTw, string EnUs, string IconFile)
    {
        public string Localize(string? lang)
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

    private static readonly Dictionary<string, ContextMenuSpec> MenuCatalog = new(StringComparer.OrdinalIgnoreCase)
    {
        ["checkout"] = new("checkout", "SVN 检出 (Checkout)...", "SVN 簽出 (Checkout)...", "SVN Checkout...", "checkout.ico"),
        ["update"] = new("update", "SVN 更新 (Update)", "SVN 更新 (Update)", "SVN Update", "update.ico"),
        ["commit"] = new("commit", "SVN 提交 (Commit)...", "SVN 提交 (Commit)...", "SVN Commit...", "commit.ico"),
        ["add"] = new("add", "SVN 添加 (Add)", "SVN 加入版本控制 (Add)", "SVN Add", "Overlays\\overlay_added.ico"),
        ["undoadd"] = new("undoadd", "SVN 撤销添加 (Undo Add)", "SVN 復原加入 (Undo Add)", "SVN Undo Add", "revert.ico"),
        ["ignore"] = new("ignore", "加入忽略列表 (Ignore)...", "加入忽略清單 (Ignore)...", "Add to Ignore List...", "properties.ico"),
        ["resolve"] = new("resolve", "SVN 解决冲突 (Resolve)...", "SVN 解決衝突 (Resolve)...", "SVN Resolve...", "resolve.ico"),
        ["diff"] = new("diff", "SVN 对比差异 (Diff)...", "SVN 對比差異 (Diff)...", "SVN Diff...", "repostatus.ico"),
        ["diff_two"] = new("diff", "对比所选两个文件 (Diff)...", "對比所選兩個檔案 (Diff)...", "Diff Selected 2 Files...", "repostatus.ico"),
        ["selectdiffleft"] = new("selectdiffleft", "设为左侧对比文件 (Select Left for Diff)", "設為左側對比檔案 (Select Left for Diff)", "Select Left File for Diff", "repostatus.ico"),
        ["diffwithleft"] = new("diffwithleft", "与已选左侧文件对比 (Compare with Left)...", "與已選左側檔案對比 (Compare with Left)...", "Compare with Selected Left File...", "repostatus.ico"),
        ["revert"] = new("revert", "SVN 安全还原 (Revert)...", "SVN 安全還原 (Revert)...", "SVN Safe Revert...", "revert.ico"),
        ["cleanup"] = new("cleanup", "SVN 深度清理 (Clean up)...", "SVN 深度清理 (Clean up)...", "SVN Clean up...", "cleanup.ico"),
        ["get_lock"] = new("get_lock", "SVN 获取排他锁 (Get Lock)...", "SVN 取得排他鎖 (Get Lock)...", "SVN Get Lock...", "lock.ico"),
        ["release_lock"] = new("release_lock", "SVN 释放锁 (Release Lock)...", "SVN 釋放鎖 (Release Lock)...", "SVN Release Lock...", "unlock.ico"),
        ["show_log"] = new("show_log", "SVN 查看日志 (Show Log)...", "SVN 查看日誌 (Show Log)...", "SVN Show Log...", "log.ico"),
        ["blame"] = new("blame", "SVN 代码逐行溯源 (Blame)...", "SVN 程式碼逐行溯源 (Blame)...", "SVN Blame...", "blame.ico"),
        ["repo_browser"] = new("repo_browser", "SVN 版本浏览器 (Repo-Browser)...", "SVN 儲存庫瀏覽器 (Repo-Browser)...", "SVN Repo-Browser...", "repobrowser.ico"),
        ["check_mods"] = new("check_mods", "SVN 检查修改 (Check Modifications)...", "SVN 檢查修改 (Check Modifications)...", "SVN Check Modifications...", "repostatus.ico"),
        ["revisiongraph"] = new("revisiongraph", "SVN 分支演进图谱 (Revision Graph)...", "SVN 分支演進圖譜 (Revision Graph)...", "SVN Revision Graph...", "graph.ico"),
        ["comparerevisions"] = new("comparerevisions", "SVN 对比版本与增量包 (Compare)...", "SVN 對比版本與增量包 (Compare)...", "SVN Compare Revisions...", "repostatus.ico"),
        ["branch"] = new("branch", "SVN 分支与标签 (Branch/Tag)...", "SVN 分支與標籤 (Branch/Tag)...", "SVN Branch / Tag...", "branch.ico"),
        ["switch"] = new("switch", "SVN 切换分支 (Switch)...", "SVN 切換分支 (Switch)...", "SVN Switch...", "switch.ico"),
        ["merge"] = new("merge", "SVN 三模式合并向导 (Merge)...", "SVN 合併精靈 (Merge)...", "SVN Merge...", "merge.ico"),
        ["shelve"] = new("shelve", "SVN 搁置 (Shelve)...", "SVN 擱置 (Shelve)...", "SVN Shelve...", "shelve.ico"),
        ["unshelve"] = new("unshelve", "SVN 取消搁置 (Unshelve)...", "SVN 取消擱置 (Unshelve)...", "SVN Unshelve...", "unshelve.ico"),
        ["createpatch"] = new("createpatch", "SVN 创建补丁 (Create Patch)...", "SVN 建立修補檔 (Create Patch)...", "SVN Create Patch...", "createpatch.ico"),
        ["applypatch"] = new("applypatch", "SVN 应用补丁 (Apply Patch)...", "SVN 套用修補檔 (Apply Patch)...", "SVN Apply Patch...", "applypatch.ico"),
        ["properties"] = new("properties", "SVN 属性与元数据 (Properties)...", "SVN 屬性與中繼資料 (Properties)...", "SVN Properties...", "properties.ico"),
        ["maintenance"] = new("maintenance", "SVN 重定位与导入导出 (Maintenance)...", "SVN 重新定位與匯入匯出 (Maintenance)...", "SVN Relocate & Import/Export...", "relocate.ico"),
        ["monitor"] = new("monitor", "SVN 托盘仓库监控器 (Project Monitor)...", "SVN 系統匣儲存庫監控器 (Project Monitor)...", "SVN Project Monitor...", "monitor.ico"),
        ["settings"] = new("settings", "SVN 设置与控制中心 (Settings)...", "SVN 設定與控制中心 (Settings)...", "SVN Settings...", "app.ico")
    };

    private sealed record SelectedTargetState(
        string RawPath,
        string NormPath,
        bool IsDir,
        bool IsFile,
        bool InsideWc,
        string WcRoot,
        SvnBadgeState Badge);

    private void EnsureWorkingCopyBaselineSeededForMenu(string wcRoot)
    {
        if (_readyWcRoots.ContainsKey(wcRoot))
            return;

        try
        {
            var fastMap = SqliteCacheService.ScanWcDbTrackedNodesFast(wcRoot);
            foreach (var (path, state) in fastMap)
                _hotBadgeMap.TryAdd(NormalizeKey(path), state);
            _readyWcRoots[wcRoot] = 1;
        }
        catch
        {
        }

        if (_seedingWcRoots.TryAdd(wcRoot, 1))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    try { _config.RegisterWorkingCopy(wcRoot); } catch { }
                    await RegisterAndRefreshWorkingCopyAsync(wcRoot);
                    NotifyObservedDirectoriesUpdated(wcRoot, clearObserved: true);
                }
                catch { }
                finally
                {
                    _seedingWcRoots.TryRemove(wcRoot, out _);
                }
            });
        }
    }

    private static bool IsDotSvnInternalPath(string path)
    {
        ReadOnlySpan<char> span = path.AsSpan();
        int idx = span.IndexOf(".svn", StringComparison.OrdinalIgnoreCase);
        while (idx >= 0)
        {
            bool startOk = idx == 0 || span[idx - 1] is '\\' or '/';
            int after = idx + 4;
            bool endOk = after == span.Length || span[after] is '\\' or '/';
            if (startOk && endOk)
                return true;
            var rest = span[after..];
            int rel = rest.IndexOf(".svn", StringComparison.OrdinalIgnoreCase);
            idx = rel >= 0 ? after + rel : -1;
        }
        return false;
    }

    private static bool HasSavedLeftDiffCandidate(string? currentSingleFilePath)
    {
        try
        {
            var stateFile = Path.Combine(Path.GetTempPath(), "CrossSVN", "selected_diff_left.txt");
            if (!File.Exists(stateFile)) return false;
            var saved = File.ReadAllText(stateFile, Encoding.UTF8).Trim();
            if (string.IsNullOrEmpty(saved) || !File.Exists(saved)) return false;
            if (!string.IsNullOrEmpty(currentSingleFilePath) &&
                string.Equals(Path.GetFullPath(saved), Path.GetFullPath(currentSingleFilePath), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Dynamically tailors TortoiseSVN-style Option B primary &amp; cascading submenu items according to
    /// live target state (S0..S8 + Multi-Select + 2-File Diff + Saved Left Diff) (FR-01-04).
    /// </summary>
    private IpcEnvelope BuildDynamicContextMenu(IReadOnlyList<string> selectedPaths)
    {
        if (selectedPaths.Count == 0 || selectedPaths.Any(IsDotSvnInternalPath))
        {
            return new IpcEnvelope
            {
                TopItems = [],
                SubmenuItems = [],
                TopMenu = [],
                SubMenu = []
            };
        }

        try { _config.ReloadIfChangedOnDisk(); } catch { }
        var lang = _config.Current.Language;

        var items = new List<SelectedTargetState>(selectedPaths.Count);
        foreach (var raw in selectedPaths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var norm = NormalizeKey(raw);
            bool isDir = Directory.Exists(norm);
            bool isFile = !isDir && File.Exists(norm);
            bool insideWc = TryFindWorkingCopyRootFast(norm, out var wcRoot);
            if (insideWc)
                EnsureWorkingCopyBaselineSeededForMenu(wcRoot);

            var badge = insideWc && _hotBadgeMap.TryGetValue(norm, out var b)
                ? b
                : SvnBadgeState.None;

            if (!isDir && !isFile && badge != SvnBadgeState.None)
                isFile = true;

            items.Add(new SelectedTargetState(raw, norm, isDir, isFile, insideWc, wcRoot, badge));
        }

        if (items.Count == 0)
        {
            return new IpcEnvelope { TopItems = [], SubmenuItems = [], TopMenu = [], SubMenu = [] };
        }

        var topKeys = new List<string>();
        var subKeys = new List<string>();
        bool twoFilesSelected = items.Count == 2 && items.All(static x => x.IsFile);

        if (items.Count >= 2)
        {
            bool anyInsideWc = items.Any(static x => x.InsideWc);
            if (!anyInsideWc)
            {
                if (twoFilesSelected)
                    topKeys.Add("diff_two");
                subKeys.AddRange(["repo_browser", "-", "settings"]);
            }
            else
            {
                bool allFiles = items.All(static x => x.IsFile);
                bool anyTracked = items.Any(static x => x.Badge != SvnBadgeState.None);
                bool anyUnversioned = items.Any(static x => x.InsideWc && x.Badge == SvnBadgeState.None);
                bool anyConflicted = items.Any(static x => x.Badge == SvnBadgeState.Conflicted);
                bool anyAdded = items.Any(static x => x.Badge == SvnBadgeState.Added);
                bool allAdded = items.All(static x => x.Badge == SvnBadgeState.Added);
                bool anyNonAddedDirty = items.Any(static x => x.Badge is SvnBadgeState.Modified or SvnBadgeState.DeletedOrMissing or SvnBadgeState.Conflicted);
                bool anyCommittable = anyUnversioned || items.Any(static x => x.Badge is SvnBadgeState.Modified or SvnBadgeState.Added or SvnBadgeState.DeletedOrMissing);
                bool anyLocked = items.Any(static x => x.Badge == SvnBadgeState.Locked);
                bool anyLockableFile = allFiles && items.Any(static x => x.Badge is SvnBadgeState.Normal or SvnBadgeState.Modified or SvnBadgeState.NeedsLock);

                if (twoFilesSelected) topKeys.Add("diff_two");
                if (anyConflicted) topKeys.Add("resolve");
                if (!anyTracked && anyUnversioned) topKeys.Add("add");
                if (allAdded)
                {
                    if (topKeys.Count < 3) topKeys.Add("commit");
                    if (topKeys.Count < 3) topKeys.Add("undoadd");
                }
                else
                {
                    if (anyTracked && topKeys.Count < 3) topKeys.Add("update");
                    if (anyCommittable && topKeys.Count < 3) topKeys.Add("commit");
                }

                if (anyUnversioned)
                {
                    if (!topKeys.Contains("add")) subKeys.Add("add");
                    subKeys.Add("ignore");
                    subKeys.Add("-");
                }
                if (!allAdded && anyTracked && !topKeys.Contains("update")) subKeys.Add("update");
                if (anyCommittable && !topKeys.Contains("commit")) subKeys.Add("commit");
                if (anyAdded && !topKeys.Contains("undoadd")) subKeys.Add("undoadd");
                if (anyNonAddedDirty) subKeys.Add("revert");
                if (anyLockableFile) subKeys.Add("get_lock");
                if (anyLocked) subKeys.Add("release_lock");
                subKeys.Add("-");
                if (anyTracked)
                {
                    subKeys.Add("check_mods");
                    subKeys.Add("cleanup");
                    subKeys.Add("-");
                }
                subKeys.Add("settings");
            }
        }
        else
        {
            var t = items[0];
            bool hasLeft = t.IsFile && HasSavedLeftDiffCandidate(t.NormPath);

            if (!t.InsideWc)
            {
                if (t.IsDir)
                {
                    topKeys.Add("checkout");
                    subKeys.AddRange(["repo_browser", "maintenance", "-", "monitor", "settings"]);
                }
                else
                {
                    if (hasLeft) topKeys.Add("diffwithleft");
                    subKeys.Add("selectdiffleft");
                    subKeys.AddRange(["-", "repo_browser", "settings"]);
                }
            }
            else if (t.Badge == SvnBadgeState.None)
            {
                topKeys.AddRange(["add", "ignore", "commit"]);
                if (t.IsFile)
                {
                    subKeys.Add("selectdiffleft");
                    if (hasLeft) subKeys.Add("diffwithleft");
                    subKeys.Add("-");
                }
                subKeys.AddRange(["check_mods", "-", "settings"]);
            }
            else if (t.IsDir)
            {
                if (t.Badge == SvnBadgeState.Added)
                {
                    // Newly `svn add`ed directory not yet committed to repository: Commit + Undo Add on top!
                    topKeys.AddRange(["commit", "undoadd"]);
                    subKeys.AddRange(["check_mods", "shelve", "properties", "-", "settings"]);
                }
                else
                {
                    var dirPrefix = t.NormPath + Path.DirectorySeparatorChar;
                    bool hasAddedChild = _hotBadgeMap.Any(kv => kv.Value == SvnBadgeState.Added && kv.Key.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase));

                    if (t.Badge == SvnBadgeState.Conflicted)
                        topKeys.AddRange(["resolve", "update", "commit"]);
                    else
                        topKeys.AddRange(["update", "commit"]);

                    subKeys.AddRange(["show_log", "repo_browser", "check_mods", "diff", "revisiongraph", "comparerevisions", "-"]);
                    subKeys.AddRange(["resolve", "revert", "cleanup", "get_lock", "release_lock"]);
                    if (hasAddedChild) subKeys.Add("undoadd");
                    subKeys.Add("-");
                    subKeys.AddRange(["branch", "switch", "merge", "maintenance", "-"]);
                    subKeys.AddRange(["add", "shelve", "unshelve", "createpatch", "applypatch", "properties", "-"]);
                    subKeys.AddRange(["monitor", "settings"]);
                }
            }
            else
            {
                switch (t.Badge)
                {
                    case SvnBadgeState.Conflicted:
                        topKeys.AddRange(["resolve", "diff", "revert"]);
                        subKeys.AddRange(["update", "check_mods", "show_log", "-"]);
                        subKeys.Add("selectdiffleft");
                        if (hasLeft) subKeys.Add("diffwithleft");
                        subKeys.AddRange(["-", "properties", "cleanup", "-", "settings"]);
                        break;

                    case SvnBadgeState.Modified:
                        topKeys.AddRange(["diff", "commit", "revert"]);
                        subKeys.AddRange(["update", "shelve", "get_lock", "-"]);
                        subKeys.AddRange(["show_log", "blame", "repo_browser", "revisiongraph", "comparerevisions", "-"]);
                        subKeys.Add("selectdiffleft");
                        if (hasLeft) subKeys.Add("diffwithleft");
                        subKeys.AddRange(["-", "branch", "switch", "properties", "-", "settings"]);
                        break;

                    case SvnBadgeState.Added:
                        topKeys.AddRange(["commit", "undoadd"]);
                        subKeys.AddRange(["shelve", "properties", "-"]);
                        subKeys.Add("selectdiffleft");
                        if (hasLeft) subKeys.Add("diffwithleft");
                        subKeys.AddRange(["-", "settings"]);
                        break;

                    case SvnBadgeState.DeletedOrMissing:
                        topKeys.AddRange(["commit", "revert"]);
                        subKeys.AddRange(["show_log", "check_mods", "-", "settings"]);
                        break;

                    case SvnBadgeState.Locked:
                        topKeys.AddRange(["commit", "release_lock", "diff"]);
                        subKeys.AddRange(["update", "revert", "-"]);
                        subKeys.AddRange(["show_log", "blame", "repo_browser", "revisiongraph", "comparerevisions", "-"]);
                        subKeys.Add("selectdiffleft");
                        if (hasLeft) subKeys.Add("diffwithleft");
                        subKeys.AddRange(["-", "properties", "settings"]);
                        break;

                    default:
                        if (t.Badge == SvnBadgeState.NeedsLock)
                        {
                            topKeys.AddRange(["update", "get_lock"]);
                            subKeys.AddRange(["show_log", "blame", "repo_browser", "revisiongraph", "comparerevisions", "-"]);
                        }
                        else
                        {
                            topKeys.AddRange(["update", "show_log"]);
                            subKeys.AddRange(["get_lock", "blame", "repo_browser", "revisiongraph", "comparerevisions", "-"]);
                        }
                        subKeys.Add("selectdiffleft");
                        if (hasLeft) subKeys.Add("diffwithleft");
                        subKeys.AddRange(["-", "branch", "switch", "properties", "-", "settings"]);
                        break;
                }
            }
        }

        var topMenu = MaterializeMenuDtos(topKeys, lang);
        var subMenu = MaterializeMenuDtos(subKeys, lang);

        return new IpcEnvelope
        {
            TopItems = topMenu.Where(static m => m.Id != "-").Select(static m => m.Id).ToList(),
            SubmenuItems = subMenu.Where(static m => m.Id != "-").Select(static m => m.Id).ToList(),
            TopMenu = topMenu,
            SubMenu = subMenu
        };
    }

    private static List<IpcMenuItemDto> MaterializeMenuDtos(List<string> rawKeys, string? lang)
    {
        var list = new List<IpcMenuItemDto>(rawKeys.Count);
        bool lastWasSep = true;

        foreach (var k in rawKeys)
        {
            if (k == "-")
            {
                if (!lastWasSep)
                {
                    list.Add(new IpcMenuItemDto { Id = "-", Title = "-", Icon = string.Empty });
                    lastWasSep = true;
                }
                continue;
            }

            if (!MenuCatalog.TryGetValue(k, out var spec))
                continue;

            list.Add(new IpcMenuItemDto
            {
                Id = spec.Id,
                Title = spec.Localize(lang),
                Icon = spec.IconFile
            });
            lastWasSep = false;
        }

        while (list.Count > 0 && list[^1].Id == "-")
            list.RemoveAt(list.Count - 1);

        return list;
    }

    private static void SpawnGuiProcess(string command, IReadOnlyList<string> paths)
    {
        try
        {
            var baseDir = AppContext.BaseDirectory;
            var primaryName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "CrossSVN.exe" : "CrossSVN";
            var legacyName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "xsvn-gui.exe" : "xsvn-gui";
            var guiExe = Path.Combine(baseDir, primaryName);
            if (!File.Exists(guiExe))
                guiExe = Path.Combine(baseDir, legacyName);
            if (!File.Exists(guiExe)) return;

            // On macOS, launch via `/usr/bin/open -n -a CrossSVN.app --args ...` so LaunchServices activates
            // the new dialog window in the foreground above Finder even when triggered from background daemon.
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                var appBundle = Path.GetFullPath(Path.Combine(baseDir, "..", ".."));
                if (appBundle.EndsWith(".app", StringComparison.OrdinalIgnoreCase) && Directory.Exists(appBundle))
                {
                    var openPsi = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false, CreateNoWindow = true };
                    openPsi.ArgumentList.Add("-n");
                    openPsi.ArgumentList.Add("-a");
                    openPsi.ArgumentList.Add(appBundle);
                    openPsi.ArgumentList.Add("--args");
                    openPsi.ArgumentList.Add("--command");
                    openPsi.ArgumentList.Add(command);
                    if (paths.Count > 0)
                    {
                        openPsi.ArgumentList.Add("--path");
                        openPsi.ArgumentList.Add(string.Join("*", paths));
                    }
                    Process.Start(openPsi);
                    return;
                }
            }

            var psi = new ProcessStartInfo(guiExe) { UseShellExecute = false };
            psi.ArgumentList.Add("--command");
            psi.ArgumentList.Add(command);
            if (paths.Count > 0)
            {
                psi.ArgumentList.Add("--path");
                psi.ArgumentList.Add(string.Join("*", paths));
            }
            Process.Start(psi);
        }
        catch
        {
        }
    }

    private static string FormatBadgeCode(SvnBadgeState badge) => badge switch
    {
        SvnBadgeState.Conflicted => "CONFLICTED",
        SvnBadgeState.Modified => "MODIFIED",
        SvnBadgeState.DeletedOrMissing => "DELETED",
        SvnBadgeState.Added => "ADDED",
        SvnBadgeState.Locked => "LOCKED",
        SvnBadgeState.NeedsLock => "NEEDS_LOCK",
        SvnBadgeState.Normal => "NORMAL",
        _ => "NONE"
    };

    private static string NormalizeKey(string path)
        => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync();
            _cts.Dispose();
        }
        foreach (var (_, timerCts) in _debounceTimers)
        {
            try { timerCts.Cancel(); timerCts.Dispose(); } catch { }
        }
        _debounceTimers.Clear();
        foreach (var w in _watchers.Values)
            w.Dispose();
        _watchers.Clear();
        if (_acceptLoopTask is not null)
        {
            try { await _acceptLoopTask; } catch { }
        }
        foreach (var sem in _wcRefreshLocks.Values)
            sem.Dispose();
        _wcRefreshLocks.Clear();
    }
}

/// <summary>
/// Non-blocking IPC client with strict hard timeout (default 20ms for shell extension queries, NFR #1).
/// </summary>
public static class ShellIpcClient
{
    public static void NotifyWorkingCopyChangedFireAndForget(string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
            return;

        var dirCopy = workingDirectory;
        _ = Task.Run(async () =>
        {
            try
            {
                await SendAsync(new IpcEnvelope
                {
                    Event = "ObserveDirectory",
                    Params = new IpcRequestParams { Dir = dirCopy, Active = true }
                }, timeoutMs: 80);
            }
            catch
            {
            }
        });
    }

    public static async Task<IpcEnvelope?> SendAsync(
        IpcEnvelope request,
        int timeoutMs = 20,
        string? customEndpoint = null)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            Stream stream;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                var pipe = new NamedPipeClientStream(".", IpcEndpointLocator.GetWindowsPipeName(customEndpoint), PipeDirection.InOut, PipeOptions.Asynchronous);
                try
                {
                    await pipe.ConnectAsync(timeoutMs, cts.Token).ConfigureAwait(false);
                    stream = pipe;
                }
                catch
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }
            else
            {
                var sockPath = IpcEndpointLocator.GetUnixSocketPath(customEndpoint);
                if (!File.Exists(sockPath))
                    return null;

                var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await sock.ConnectAsync(new UnixDomainSocketEndPoint(sockPath), cts.Token).ConfigureAwait(false);
                    stream = new NetworkStream(sock, ownsSocket: true);
                }
                catch
                {
                    sock.Dispose();
                    throw;
                }
            }

            await using (stream.ConfigureAwait(false))
            await using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true })
            using (var reader = new StreamReader(stream, new UTF8Encoding(false), leaveOpen: true))
            {
                var payload = JsonSerializer.Serialize(request, new JsonSerializerOptions
                {
                    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
                });
                await writer.WriteLineAsync(payload.AsMemory(), cts.Token).ConfigureAwait(false);
                var respLine = await reader.ReadLineAsync(cts.Token).ConfigureAwait(false);
                return string.IsNullOrEmpty(respLine) ? null : JsonSerializer.Deserialize<IpcEnvelope>(respLine);
            }
        }
        catch
        {
            // Zero-blocking fallback per NFR #1
            return null;
        }
    }
}
