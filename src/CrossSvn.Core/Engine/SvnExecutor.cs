using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using CrossSvn.Core.Configuration;
using CrossSvn.Core.Ipc;
using CrossSvn.Core.Models;
using CrossSvn.Core.Platform;

namespace CrossSvn.Core.Engine;

public sealed record SvnCommandResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    long ElapsedMilliseconds)
{
    public bool IsSuccess => ExitCode == 0;

    public bool IsAuthenticationFailure =>
        StandardError.Contains("E170001", StringComparison.OrdinalIgnoreCase) ||
        StandardError.Contains("E215004", StringComparison.OrdinalIgnoreCase) ||
        StandardError.Contains("E175013", StringComparison.OrdinalIgnoreCase) ||
        StandardError.Contains("E220001", StringComparison.OrdinalIgnoreCase) ||
        StandardError.Contains("Authentication failed", StringComparison.OrdinalIgnoreCase) ||
        StandardError.Contains("Authorization failed", StringComparison.OrdinalIgnoreCase) ||
        StandardError.Contains("No more credentials", StringComparison.OrdinalIgnoreCase) ||
        StandardError.Contains("Can't get username or password", StringComparison.OrdinalIgnoreCase) ||
        StandardError.Contains("Authentication required", StringComparison.OrdinalIgnoreCase) ||
        StandardError.Contains("Access denied", StringComparison.OrdinalIgnoreCase) ||
        StandardError.Contains("401 Unauthorized", StringComparison.OrdinalIgnoreCase) ||
        StandardError.Contains("403 Forbidden", StringComparison.OrdinalIgnoreCase) ||
        (StandardError.Contains("Access to ", StringComparison.OrdinalIgnoreCase) &&
         StandardError.Contains("forbidden", StringComparison.OrdinalIgnoreCase)) ||
        StandardError.Contains("认证失败", StringComparison.Ordinal) ||
        StandardError.Contains("授权失败", StringComparison.Ordinal) ||
        StandardError.Contains("拒绝访问", StringComparison.Ordinal) ||
        StandardError.Contains("禁止访问", StringComparison.Ordinal) ||
        StandardError.Contains("没有更多凭据", StringComparison.Ordinal);

    public bool IsSslCertificateUntrusted =>
        StandardError.Contains("E230001", StringComparison.OrdinalIgnoreCase) ||
        StandardError.Contains("Server SSL certificate untrusted", StringComparison.OrdinalIgnoreCase);

    public bool IsUnknownSshHostKey =>
        StandardError.Contains("Host key verification failed", StringComparison.OrdinalIgnoreCase) ||
        StandardError.Contains("authenticity of host", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// SVN returns E155015 when a multi-range merge hits conflicts in an intermediate range and pauses for conflict resolution before continuing.
    /// </summary>
    public bool IsMergeConflictPause =>
        StandardError.Contains("E155015", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Maintains an in-memory sanitized command execution log for FR-09-02 Diagnostics Console.
/// </summary>
public sealed class CommandLogService
{
    private readonly ConcurrentQueue<CommandLogRecord> _records = new();
    private const int MaxEntries = 300;

    public event Action<CommandLogRecord>? RecordAdded;

    public void Append(CommandLogRecord record)
    {
        _records.Enqueue(record);
        while (_records.Count > MaxEntries && _records.TryDequeue(out _)) { }
        RecordAdded?.Invoke(record);
    }

    public IReadOnlyList<CommandLogRecord> GetRecent()
    {
        var snapshot = _records.ToArray();
        Array.Reverse(snapshot);
        return snapshot;
    }
}

public sealed record SvnCredentialRequest(
    string TargetUrl,
    string? Realm,
    string ErrorDetail,
    string? SuggestedUsername,
    int AttemptNumber);

public sealed record SvnCredentialPromptResult(
    string Username,
    string Password,
    bool SaveCredentials);

/// <summary>
/// Asynchronous non-interactive SVN CLI process runner with real-time progress streaming, cancellation, and credential piping.
/// </summary>
public sealed class SvnExecutor
{
    private const int MaxInteractiveAuthRetries = 3;

    private readonly ClientConfigService _config;
    private readonly CredentialStore _credentials;
    private readonly ConcurrentDictionary<string, (string Username, string Password, bool SaveToVault)> _sessionCredentials = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _credentialPromptGate = new(1, 1);

    public CommandLogService CommandLog { get; }

    /// <summary>
    /// Optional UI callback invoked automatically whenever an SVN command fails due to missing credentials
    /// or insufficient permissions (401/403/E170001/E175013/E215004/E220001).
    /// </summary>
    public Func<SvnCredentialRequest, CancellationToken, Task<SvnCredentialPromptResult?>>? CredentialPromptHandler { get; set; }

    public SvnExecutor(
        ClientConfigService config,
        CredentialStore? credentials = null,
        CommandLogService? commandLog = null)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        ShellEnvHelper.EnsureEnvironmentHydrated();
        _config = config;
        _credentials = credentials ?? new CredentialStore(config.ConfigDirectory);
        CommandLog = commandLog ?? new CommandLogService();
    }

    public async Task<SvnCommandResult> ExecuteAsync(
        IReadOnlyList<string> args,
        string? workingDirectory = null,
        string? realmOrRepoUrl = null,
        (string Username, string Password)? explicitCredentials = null,
        bool trustAllSslFailures = false,
        IProgress<SvnProgressEvent>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveRealm = ResolveEffectiveRealm(realmOrRepoUrl, args, workingDirectory);
        var activeCred = explicitCredentials;
        bool useNoAuthCache = false;
        bool shouldSaveCredOnSuccess = false;

        if (activeCred is null && !string.IsNullOrEmpty(effectiveRealm))
        {
            if (TryGetSessionCredential(effectiveRealm, out var sess))
            {
                activeCred = (sess.Username, sess.Password);
                useNoAuthCache = !sess.SaveToVault;
            }
            else
            {
                activeCred = _credentials.GetCredential(effectiveRealm);
            }
        }

        var result = await ExecuteOnceAsync(
            args,
            workingDirectory,
            activeCred,
            useNoAuthCache,
            progress,
            cancellationToken);

        if (result.IsSuccess || !result.IsAuthenticationFailure || CredentialPromptHandler is null || cancellationToken.IsCancellationRequested)
            return result;

        for (int attempt = 1; attempt <= MaxInteractiveAuthRetries; attempt++)
        {
            var triedCred = activeCred;
            SvnCredentialPromptResult? promptResult = null;
            bool reusedUpdatedSession = false;

            await _credentialPromptGate.WaitAsync(cancellationToken);
            try
            {
                // If a concurrent request just authenticated for the same server/repo, reuse it before prompting again
                if (!string.IsNullOrEmpty(effectiveRealm) &&
                    TryGetSessionCredential(effectiveRealm, out var newerSess) &&
                    (triedCred is null ||
                     !string.Equals(newerSess.Username, triedCred.Value.Username, StringComparison.Ordinal) ||
                     !string.Equals(newerSess.Password, triedCred.Value.Password, StringComparison.Ordinal)))
                {
                    activeCred = (newerSess.Username, newerSess.Password);
                    useNoAuthCache = !newerSess.SaveToVault;
                    shouldSaveCredOnSuccess = newerSess.SaveToVault;
                    reusedUpdatedSession = true;
                }
                else
                {
                    var parsedRealm = TryExtractSvnRealmFromError(result.StandardError);
                    var displayTarget = !string.IsNullOrEmpty(effectiveRealm)
                        ? effectiveRealm
                        : (realmOrRepoUrl ?? workingDirectory ?? string.Empty);

                    var request = new SvnCredentialRequest(
                        displayTarget,
                        parsedRealm,
                        result.StandardError,
                        triedCred?.Username,
                        attempt);

                    promptResult = await CredentialPromptHandler(request, cancellationToken);
                    if (promptResult is null || string.IsNullOrWhiteSpace(promptResult.Username))
                        return result;

                    activeCred = (promptResult.Username.Trim(), promptResult.Password);
                    useNoAuthCache = !promptResult.SaveCredentials;
                    shouldSaveCredOnSuccess = promptResult.SaveCredentials;

                    if (!string.IsNullOrEmpty(effectiveRealm))
                        StoreSessionCredential(effectiveRealm, activeCred.Value.Username, activeCred.Value.Password, promptResult.SaveCredentials);
                }
            }
            finally
            {
                _credentialPromptGate.Release();
            }

            if (!reusedUpdatedSession && progress is not null && activeCred is not null)
            {
                progress.Report(new SvnProgressEvent
                {
                    Action = "Info",
                    Path = $"正在使用账号 {activeCred.Value.Username} 重新认证并重试...",
                    RawLine = $"Retrying with credentials for user {activeCred.Value.Username}"
                });
            }

            result = await ExecuteOnceAsync(
                args,
                workingDirectory,
                activeCred,
                useNoAuthCache,
                progress,
                cancellationToken);

            if (result.IsSuccess)
            {
                if (shouldSaveCredOnSuccess && activeCred is not null && !string.IsNullOrEmpty(effectiveRealm))
                {
                    _credentials.SaveCredential(effectiveRealm, activeCred.Value.Username, activeCred.Value.Password);
                }
                return result;
            }

            if (!result.IsAuthenticationFailure || cancellationToken.IsCancellationRequested)
                return result;
        }

        return result;
    }

    private string? ResolveEffectiveRealm(string? realmOrRepoUrl, IReadOnlyList<string> args, string? workingDirectory)
    {
        if (IsRemoteSvnUrl(realmOrRepoUrl))
            return realmOrRepoUrl!.Trim().TrimEnd('/');

        foreach (var arg in args)
        {
            if (IsRemoteSvnUrl(arg))
            {
                var atIdx = arg.LastIndexOf('@');
                var slashIdx = arg.LastIndexOf('/');
                var cleaned = atIdx > slashIdx ? arg[..atIdx] : arg;
                return cleaned.Trim().TrimEnd('/');
            }
        }

        var probeDir = !string.IsNullOrWhiteSpace(workingDirectory) ? workingDirectory : realmOrRepoUrl;
        if (!string.IsNullOrWhiteSpace(probeDir))
        {
            try
            {
                var norm = ClientConfigService.NormalizeWcPath(probeDir);
                var matched = _config.Current.WorkingCopies
                    .OrderByDescending(w => w.Path.Length)
                    .FirstOrDefault(w =>
                        !string.IsNullOrEmpty(w.RepositoryUrl) &&
                        !string.IsNullOrEmpty(w.Path) &&
                        (string.Equals(norm, ClientConfigService.NormalizeWcPath(w.Path), StringComparison.OrdinalIgnoreCase) ||
                         norm.StartsWith(ClientConfigService.NormalizeWcPath(w.Path) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)));
                if (matched is not null && IsRemoteSvnUrl(matched.RepositoryUrl))
                    return matched.RepositoryUrl.Trim().TrimEnd('/');
            }
            catch { }
        }

        return !string.IsNullOrWhiteSpace(realmOrRepoUrl) ? realmOrRepoUrl.Trim() : null;
    }

    private static bool IsRemoteSvnUrl(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        var s = candidate.Trim();
        return s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
               s.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
               s.StartsWith("svn://", StringComparison.OrdinalIgnoreCase) ||
               s.StartsWith("svn+ssh://", StringComparison.OrdinalIgnoreCase);
    }

    private bool TryGetSessionCredential(string realmOrUrl, out (string Username, string Password, bool SaveToVault) cred)
    {
        var norm = realmOrUrl.Trim().TrimEnd('/');
        if (_sessionCredentials.TryGetValue(norm, out cred))
            return true;

        var origin = CredentialStore.TryExtractOriginKey(norm);
        if (!string.IsNullOrEmpty(origin) && _sessionCredentials.TryGetValue(origin, out cred))
            return true;

        cred = default;
        return false;
    }

    private void StoreSessionCredential(string realmOrUrl, string username, string password, bool saveToVault)
    {
        var norm = realmOrUrl.Trim().TrimEnd('/');
        _sessionCredentials[norm] = (username, password, saveToVault);
        var origin = CredentialStore.TryExtractOriginKey(norm);
        if (!string.IsNullOrEmpty(origin))
            _sessionCredentials[origin] = (username, password, saveToVault);
    }

    private static string? TryExtractSvnRealmFromError(string stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return null;
        foreach (var rawLine in stderr.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            var lt = line.IndexOf('<');
            var gt = lt >= 0 ? line.IndexOf('>', lt + 1) : -1;
            if (lt >= 0 && gt > lt + 3)
            {
                var inside = line[(lt + 1)..gt];
                if (inside.Contains("://", StringComparison.Ordinal))
                    return line[lt..].Trim();
            }
        }
        return null;
    }

    private async Task<SvnCommandResult> ExecuteOnceAsync(
        IReadOnlyList<string> args,
        string? workingDirectory,
        (string Username, string Password)? cred,
        bool noAuthCache,
        IProgress<SvnProgressEvent>? progress,
        CancellationToken cancellationToken)
    {
        var svnBin = string.IsNullOrWhiteSpace(_config.Current.SvnExecutablePath)
            ? "svn"
            : _config.Current.SvnExecutablePath;

        var fullArgs = new List<string>(args)
        {
            "--non-interactive",
            "--trust-server-cert-failures=unknown-ca,cn-mismatch,expired,not-yet-valid,other"
        };

        if (!string.IsNullOrWhiteSpace(_config.Current.ProxyHost) && _config.Current.ProxyPort > 0)
        {
            fullArgs.Add("--config-option");
            fullArgs.Add($"servers:global:http-proxy-host={_config.Current.ProxyHost}");
            fullArgs.Add("--config-option");
            fullArgs.Add($"servers:global:http-proxy-port={_config.Current.ProxyPort}");
        }

        if (cred is not null && !string.IsNullOrEmpty(cred.Value.Username))
        {
            fullArgs.Add("--username");
            fullArgs.Add(cred.Value.Username);
            fullArgs.Add("--password-from-stdin");
            // Keep credential persistence managed strictly by CrossSVN's CredentialStore rather than
            // letting svn CLI silently write plaintext/stale entries into ~/.subversion/auth.
            fullArgs.Add("--no-auth-cache");
        }
        else if (noAuthCache)
        {
            fullArgs.Add("--no-auth-cache");
        }

        bool isXmlOutput = fullArgs.Any(a => string.Equals(a, "--xml", StringComparison.OrdinalIgnoreCase));

        var psi = new ProcessStartInfo(svnBin)
        {
            WorkingDirectory = !string.IsNullOrEmpty(workingDirectory) && Directory.Exists(workingDirectory)
                ? workingDirectory
                : Environment.CurrentDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = cred is not null && !string.IsNullOrEmpty(cred.Value.Username)
        };

        foreach (var arg in fullArgs)
            psi.ArgumentList.Add(arg);

        // Force English CLI action prefixes ("A ", "U ", "C ") when streaming non-XML output, while preserving UTF-8 filenames
        psi.Environment["LC_MESSAGES"] = "C";
        if (!string.IsNullOrWhiteSpace(_config.Current.SshPrivateKeyPath))
        {
            psi.Environment["SVN_SSH"] = $"ssh -i \"{_config.Current.SshPrivateKeyPath}\" -o BatchMode=yes";
        }

        var sw = Stopwatch.StartNew();
        using var proc = new Process { StartInfo = psi };

        var stdoutBuilder = new StringBuilder();
        var stderrBuilder = new StringBuilder();

        if (!proc.Start())
            throw new InvalidOperationException($"无法启动 SVN 可执行程序: {svnBin}");

        await using var ctr = cancellationToken.Register(() =>
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch
            {
                // Process already exited.
            }
        });

        if (psi.RedirectStandardInput && cred is not null)
        {
            await proc.StandardInput.WriteLineAsync(cred.Value.Password);
            proc.StandardInput.Close();
        }

        long completedFileBytes = 0;
        long currentRateBytesPerSec = 0;
        var pendingMaterializeFiles = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var countedFiles = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var rateWatch = Stopwatch.StartNew();

        void TryAccountFileOrQueue(string candidatePath)
        {
            if (string.IsNullOrWhiteSpace(candidatePath)) return;
            try
            {
                var full = !string.IsNullOrEmpty(workingDirectory) && !Path.IsPathRooted(candidatePath)
                    ? Path.Combine(workingDirectory, candidatePath)
                    : candidatePath;

                if (Directory.Exists(full)) return;
                if (File.Exists(full))
                {
                    var len = new FileInfo(full).Length;
                    if (len > 0 && countedFiles.TryAdd(full, 1))
                    {
                        Interlocked.Add(ref completedFileBytes, len);
                        pendingMaterializeFiles.TryRemove(full, out _);
                        return;
                    }
                }
                pendingMaterializeFiles.TryAdd(full, 1);
            }
            catch
            {
            }
        }

        void SweepPendingFiles()
        {
            foreach (var pending in pendingMaterializeFiles.Keys)
            {
                try
                {
                    if (Directory.Exists(pending))
                    {
                        pendingMaterializeFiles.TryRemove(pending, out _);
                        continue;
                    }
                    if (File.Exists(pending))
                    {
                        var len = new FileInfo(pending).Length;
                        if (countedFiles.TryAdd(pending, 1))
                            Interlocked.Add(ref completedFileBytes, len);
                        pendingMaterializeFiles.TryRemove(pending, out _);
                    }
                }
                catch
                {
                }
            }
        }

        long MeasureInFlightSvnTempBytes()
        {
            if (string.IsNullOrEmpty(workingDirectory)) return 0;
            var svnTmp = Path.Combine(workingDirectory, ".svn", "tmp");
            if (!Directory.Exists(svnTmp)) return 0;
            long sum = 0;
            try
            {
                foreach (var f in Directory.EnumerateFiles(svnTmp))
                {
                    try { sum += new FileInfo(f).Length; } catch { }
                }
            }
            catch
            {
            }
            return sum;
        }

        using var samplerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var bandwidthTask = progress is not null
            ? Task.Run(async () =>
            {
                long prevTotal = 0;
                double prevTimeSec = 0;
                double smoothedRate = 0;

                while (!samplerCts.Token.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(200, samplerCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    SweepPendingFiles();
                    long totalNow = Interlocked.Read(ref completedFileBytes) + MeasureInFlightSvnTempBytes();
                    double nowSec = rateWatch.Elapsed.TotalSeconds;
                    double dt = nowSec - prevTimeSec;

                    if (dt >= 0.15)
                    {
                        double instantRate = Math.Max(0, (totalNow - prevTotal) / dt);
                        smoothedRate = smoothedRate <= 0 ? instantRate : (smoothedRate * 0.6 + instantRate * 0.4);
                        // Fallback to overall average rate if instantaneous window just settled
                        if (smoothedRate < 1 && totalNow > 0 && nowSec > 0.05)
                            smoothedRate = totalNow / nowSec;

                        Interlocked.Exchange(ref currentRateBytesPerSec, (long)smoothedRate);
                        prevTotal = totalNow;
                        prevTimeSec = nowSec;

                        progress.Report(new SvnProgressEvent
                        {
                            Action = "Tick",
                            RawLine = string.Empty,
                            CumulativeBytes = totalNow,
                            TransferRateBytesPerSec = smoothedRate,
                            IsBandwidthTickOnly = true
                        });
                    }
                }
            }, CancellationToken.None)
            : Task.CompletedTask;

        var stdoutTask = Task.Run(async () =>
        {
            await foreach (var line in ReadLinesSmartEncodingAsync(proc.StandardOutput.BaseStream, forceUtf8: isXmlOutput, cancellationToken))
            {
                stdoutBuilder.AppendLine(line);
                if (progress is not null)
                {
                    var evt = ParseStreamingProgressLine(
                        line,
                        TryAccountFileOrQueue,
                        Interlocked.Read(ref completedFileBytes),
                        Interlocked.Read(ref currentRateBytesPerSec),
                        rateWatch.Elapsed.TotalSeconds);
                    if (evt is not null)
                        progress.Report(evt);
                }
            }
        }, cancellationToken);

        var stderrTask = Task.Run(async () =>
        {
            await foreach (var line in ReadLinesSmartEncodingAsync(proc.StandardError.BaseStream, forceUtf8: false, cancellationToken))
            {
                stderrBuilder.AppendLine(line);
                if (progress is not null && !string.IsNullOrWhiteSpace(line))
                {
                    progress.Report(new SvnProgressEvent
                    {
                        Action = "Error",
                        RawLine = line,
                        CumulativeBytes = Interlocked.Read(ref completedFileBytes),
                        TransferRateBytesPerSec = Interlocked.Read(ref currentRateBytesPerSec),
                        IsError = true
                    });
                }
            }
        }, cancellationToken);

        await Task.WhenAll(stdoutTask, stderrTask, proc.WaitForExitAsync(cancellationToken));
        await samplerCts.CancelAsync();
        await bandwidthTask;
        sw.Stop();

        if (progress is not null)
        {
            SweepPendingFiles();
            long finalBytes = Interlocked.Read(ref completedFileBytes);
            double avgRate = sw.Elapsed.TotalSeconds > 0.02 ? finalBytes / sw.Elapsed.TotalSeconds : finalBytes;
            progress.Report(new SvnProgressEvent
            {
                Action = "Tick",
                RawLine = string.Empty,
                CumulativeBytes = finalBytes,
                TransferRateBytesPerSec = avgRate,
                IsBandwidthTickOnly = true
            });
        }

        var stderrText = stderrBuilder.ToString().Trim();
        var redacted = string.Join(" ", fullArgs.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
        CommandLog.Append(new CommandLogRecord(
            DateTimeOffset.Now,
            $"svn {redacted}",
            psi.WorkingDirectory,
            proc.ExitCode,
            sw.ElapsedMilliseconds,
            stderrText.Length > 240 ? stderrText[..240] + "..." : stderrText));

        // Immediately trigger background badge refresh on the actual WC root (never on a non-WC ancestor like $HOME)
        if (proc.ExitCode == 0 && args.Count > 0 && IsWorkingCopyMutatingSubcommand(args[0]))
        {
            var notifyWcRoot = ResolveMutatedWorkingCopyRoot(psi.WorkingDirectory, args);
            if (!string.IsNullOrEmpty(notifyWcRoot))
                ShellIpcClient.NotifyWorkingCopyChangedFireAndForget(notifyWcRoot);
        }

        return new SvnCommandResult(
            proc.ExitCode,
            stdoutBuilder.ToString(),
            stderrText,
            sw.ElapsedMilliseconds);
    }

    private static string? ResolveMutatedWorkingCopyRoot(string? workingDirectory, IReadOnlyList<string> args)
    {
        if (CacheDaemonServer.TryResolveActualWcRoot(workingDirectory, out var rootFromWorkDir))
            return rootFromWorkDir;

        for (int i = 1; i < args.Count; i++)
        {
            var arg = args[i];
            if (string.IsNullOrWhiteSpace(arg) || arg.StartsWith('-') || IsRemoteSvnUrl(arg))
                continue;

            var cleaned = arg;
            var atIdx = cleaned.LastIndexOf('@');
            if (atIdx > 0 && atIdx == cleaned.Length - 1)
                cleaned = cleaned[..atIdx];

            if (CacheDaemonServer.TryResolveActualWcRoot(cleaned, out var rootFromArg))
                return rootFromArg;
        }

        return null;
    }

    private static bool IsWorkingCopyMutatingSubcommand(string subcmd) =>
        subcmd.ToLowerInvariant() is
            "checkout" or "co" or
            "update" or "up" or
            "commit" or "ci" or
            "revert" or
            "add" or
            "delete" or "del" or "remove" or "rm" or
            "move" or "mv" or "rename" or "ren" or
            "copy" or "cp" or
            "merge" or
            "switch" or "sw" or
            "resolve" or "resolved" or
            "lock" or "unlock" or
            "cleanup" or
            "propset" or "pset" or "ps" or "propdel" or "pdel" or "pd" or
            "patch" or "x-shelve" or "x-unshelve";

    private static SvnProgressEvent? ParseStreamingProgressLine(
        string line,
        Action<string> accountFileCallback,
        long currentCompletedBytes,
        long sampledRateBytesPerSec,
        double elapsedSeconds)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;

        string action = "Info";
        string pathPart = string.Empty;
        bool isConflict = false;

        if (line.Length >= 5 && (line[1] == ' ' || "UGCADR!".Contains(line[0])) && line[4] == ' ')
        {
            char c0 = line[0];
            char c1 = line[1];
            char c3 = line[3];
            pathPart = line[5..].Trim();

            if (c0 == 'C' || c1 == 'C' || c3 == 'C')
            {
                action = "Conflicted";
                isConflict = true;
            }
            else
            {
                action = c0 switch
                {
                    'A' => "Added",
                    'U' => "Updated",
                    'D' => "Deleted",
                    'G' => "Merged",
                    'R' => "Replaced",
                    'E' => "Existed",
                    _ => "Modified"
                };
            }

            if (c0 != 'D')
                accountFileCallback(pathPart);
        }
        else if (line.StartsWith("Sending", StringComparison.OrdinalIgnoreCase) ||
                 line.StartsWith("Adding", StringComparison.OrdinalIgnoreCase) ||
                 line.StartsWith("Deleting", StringComparison.OrdinalIgnoreCase))
        {
            var idx = line.IndexOf(' ');
            if (idx > 0)
            {
                action = line[..idx].Trim();
                pathPart = line[idx..].Trim();
                if (!action.Equals("Deleting", StringComparison.OrdinalIgnoreCase))
                    accountFileCallback(pathPart);
            }
        }
        else if (line.StartsWith("--- Merging ", StringComparison.OrdinalIgnoreCase) ||
                 line.StartsWith("--- 正在合并", StringComparison.Ordinal))
        {
            action = "正在合并";
            pathPart = line.Trim('-', ' ', ':');
        }
        else if (line.StartsWith("--- Recording mergeinfo", StringComparison.OrdinalIgnoreCase) ||
                 line.StartsWith("--- 记录合并信息", StringComparison.Ordinal))
        {
            action = "记录合并信息";
            pathPart = line.Trim('-', ' ', ':');
        }
        else if (line.StartsWith("Summary of conflicts", StringComparison.OrdinalIgnoreCase) ||
                 line.StartsWith("Text conflicts:", StringComparison.OrdinalIgnoreCase) ||
                 line.StartsWith("Tree conflicts:", StringComparison.OrdinalIgnoreCase) ||
                 line.StartsWith("Property conflicts:", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("冲突概要", StringComparison.Ordinal))
        {
            action = "警告!";
            pathPart = line.Trim();
            isConflict = true;
        }
        else if (line.StartsWith("Updating ", StringComparison.OrdinalIgnoreCase) ||
                 line.StartsWith("正在升级", StringComparison.Ordinal))
        {
            action = "Updating";
            pathPart = line;
        }
        else if (line.Contains("external", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("外部", StringComparison.Ordinal))
        {
            action = "External";
            pathPart = line;
        }
        else if (line.StartsWith("At revision", StringComparison.OrdinalIgnoreCase) ||
                 line.StartsWith("Updated to revision", StringComparison.OrdinalIgnoreCase) ||
                 line.StartsWith("Checked out revision", StringComparison.OrdinalIgnoreCase) ||
                 line.StartsWith("Committed revision", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("版本", StringComparison.Ordinal))
        {
            action = "Completed";
            pathPart = line;
        }
        else if (line.StartsWith("正在增加", StringComparison.Ordinal))
        {
            action = "Adding";
            pathPart = line[4..].Trim();
            accountFileCallback(pathPart);
        }
        else if (line.StartsWith("正在发送", StringComparison.Ordinal))
        {
            action = "Sending";
            pathPart = line[4..].Trim();
            accountFileCallback(pathPart);
        }
        else if (line.StartsWith("正在删除", StringComparison.Ordinal))
        {
            action = "Deleting";
            pathPart = line[4..].Trim();
        }
        else
        {
            pathPart = line.Trim();
        }

        double rate = sampledRateBytesPerSec > 0
            ? sampledRateBytesPerSec
            : (elapsedSeconds > 0.05 ? currentCompletedBytes / elapsedSeconds : 0);

        return new SvnProgressEvent
        {
            Action = action,
            Path = pathPart,
            RawLine = line,
            CumulativeBytes = currentCompletedBytes,
            TransferRateBytesPerSec = rate,
            IsConflict = isConflict
        };
    }

    /// <summary>
    /// Decodes each line as strict UTF-8 first (`--xml` & macOS/Linux), automatically falling back to OS ANSI codepage (e.g. GBK CP936 on Chinese Windows)
    /// when `svn checkout/update` outputs non-UTF8 localized file paths.
    /// </summary>
    private static async IAsyncEnumerable<string> ReadLinesSmartEncodingAsync(
        Stream stream,
        bool forceUtf8,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        Encoding fallbackEncoding;
        try
        {
            int ansiCp = System.Globalization.CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
            fallbackEncoding = ansiCp > 0 ? Encoding.GetEncoding(ansiCp) : Encoding.UTF8;
        }
        catch
        {
            fallbackEncoding = Encoding.UTF8;
        }

        if (forceUtf8)
        {
            using var utf8Reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 16384, leaveOpen: true);
            string? line;
            while ((line = await utf8Reader.ReadLineAsync(ct)) is not null)
                yield return line;
            yield break;
        }

        var readBuf = new byte[8192];
        var lineBytes = new MemoryStream(512);

        while (true)
        {
            int n = await stream.ReadAsync(readBuf.AsMemory(0, readBuf.Length), ct);
            if (n <= 0) break;

            for (int i = 0; i < n; i++)
            {
                byte b = readBuf[i];
                if (b == (byte)'\n')
                {
                    yield return DecodeLineBuffer(lineBytes, strictUtf8, fallbackEncoding);
                    lineBytes.SetLength(0);
                }
                else if (b != (byte)'\r')
                {
                    lineBytes.WriteByte(b);
                }
            }
        }

        if (lineBytes.Length > 0)
            yield return DecodeLineBuffer(lineBytes, strictUtf8, fallbackEncoding);
    }

    private static string DecodeLineBuffer(MemoryStream ms, Encoding strictUtf8, Encoding fallbackEncoding)
    {
        var span = ms.GetBuffer().AsSpan(0, (int)ms.Length);
        try
        {
            return strictUtf8.GetString(span);
        }
        catch (DecoderFallbackException)
        {
            return fallbackEncoding.GetString(span);
        }
    }
}
