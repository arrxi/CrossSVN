using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using CrossSvn.Core.Configuration;
using CrossSvn.Core.Engine;

namespace CrossSvn.Core.Platform;

public enum ClientHookStage
{
    StartCommit,
    CheckCommit,
    PreCommit,
    PostCommit,
    StartUpdate,
    PreUpdate,
    PostUpdate,
    PreLock,
    PostLock
}

public sealed class ClientHookRule
{
    public ClientHookStage Stage { get; set; } = ClientHookStage.PreCommit;
    public string WorkingCopyPrefix { get; set; } = "*";
    public string CommandLine { get; set; } = string.Empty;
    public bool WaitAndBlockOnFailure { get; set; } = true;
    public bool Enabled { get; set; } = true;
}

public sealed record ClientHookExecutionResult(
    bool Allowed,
    string? BlockedErrorMessage,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Cross-platform Client Lifecycle Hook Runner (FR-08-02).
/// Supports local configured hooks, OS-dispatched `xsvn:*hook` repository properties,
/// and legacy Windows `tsvn:*hook` properties with automatic `.bat`/`.exe` -> `.sh`/`.py` sibling fallback.
/// </summary>
public sealed class ClientHookService
{
    private readonly ClientConfigService _config;
    private readonly SvnExecutor _executor;

    public ClientHookService(ClientConfigService config, SvnExecutor executor)
    {
        _config = config;
        _executor = executor;
    }

    public async Task<ClientHookExecutionResult> RunHooksAsync(
        ClientHookStage stage,
        string workingCopyPath,
        IReadOnlyList<string> targetPaths,
        string? message = null,
        CancellationToken ct = default)
    {
        var warnings = new List<string>();
        var fullWc = Directory.Exists(workingCopyPath)
            ? Path.GetFullPath(workingCopyPath)
            : (Path.GetDirectoryName(Path.GetFullPath(workingCopyPath)) ?? Environment.CurrentDirectory);

        var commandsToRun = new List<(string Command, bool IsLegacyTsvnProp, bool BlockOnFail)>();

        // 1. Local settings hooks matching working copy path or '*'
        foreach (var rule in _config.Current.ClientHooks)
        {
            if (!rule.Enabled || rule.Stage != stage || string.IsNullOrWhiteSpace(rule.CommandLine))
                continue;

            bool matches = rule.WorkingCopyPrefix == "*" ||
                           fullWc.StartsWith(rule.WorkingCopyPrefix, StringComparison.OrdinalIgnoreCase);
            if (matches)
                commandsToRun.Add((rule.CommandLine.Trim(), false, rule.WaitAndBlockOnFailure));
        }

        // 2. Repository inherited hook properties (`xsvn:*hook` + `tsvn:*hook`)
        if (Directory.Exists(fullWc))
        {
            var propRes = await _executor.ExecuteAsync(
                ["proplist", "--xml", "-v", "--show-inherited-props", fullWc],
                workingDirectory: fullWc,
                cancellationToken: ct);

            if (propRes.IsSuccess)
            {
                var props = SvnXmlParsers.ParsePropListXml(propRes.StandardOutput);
                var propKey = StageToHookKey(stage);
                var osSuffix = GetCurrentOsSuffix();

                if (props.TryGetValue($"xsvn:{propKey}.{osSuffix}", out var osSpecificHook) && !string.IsNullOrWhiteSpace(osSpecificHook))
                {
                    commandsToRun.Add((osSpecificHook.Trim(), false, true));
                }
                else if (props.TryGetValue($"xsvn:{propKey}", out var crossHook) && !string.IsNullOrWhiteSpace(crossHook))
                {
                    commandsToRun.Add((crossHook.Trim(), false, true));
                }
                else if (props.TryGetValue($"tsvn:{propKey}", out var legacyTsvnHook) && !string.IsNullOrWhiteSpace(legacyTsvnHook))
                {
                    commandsToRun.Add((legacyTsvnHook.Trim(), true, true));
                }
            }
        }

        if (commandsToRun.Count == 0)
            return new ClientHookExecutionResult(true, null, warnings);

        var pathListFile = Path.Combine(Path.GetTempPath(), $"xsvn_hookpaths_{Guid.NewGuid():N}.txt");
        var msgFile = Path.Combine(Path.GetTempPath(), $"xsvn_hookmsg_{Guid.NewGuid():N}.txt");

        try
        {
            var utf8NoBom = new UTF8Encoding(false);
            await File.WriteAllLinesAsync(pathListFile, targetPaths, utf8NoBom, ct);
            await File.WriteAllTextAsync(msgFile, message ?? string.Empty, utf8NoBom, ct);

            foreach (var (rawCmd, isLegacyProp, blockOnFail) in commandsToRun)
            {
                var expanded = rawCmd
                    .Replace("%WCROOT%", fullWc, StringComparison.OrdinalIgnoreCase)
                    .Replace("%REPOROOT%", fullWc, StringComparison.OrdinalIgnoreCase)
                    .Replace("%PATHS%", $"\"{pathListFile}\"", StringComparison.OrdinalIgnoreCase)
                    .Replace("%MSGFILE%", $"\"{msgFile}\"", StringComparison.OrdinalIgnoreCase)
                    .Replace("%CWD%", fullWc, StringComparison.OrdinalIgnoreCase);

                var resolved = ResolveCrossPlatformCommand(expanded, fullWc, isLegacyProp, out var fallbackWarning);
                if (!string.IsNullOrEmpty(fallbackWarning))
                    warnings.Add(fallbackWarning);

                if (resolved is null)
                    continue;

                var (exitCode, stdout, stderr) = await ExecuteHookProcessAsync(resolved, pathListFile, msgFile, fullWc, ct);
                if (exitCode != 0 && blockOnFail)
                {
                    var detail = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim() : stdout.Trim();
                    return new ClientHookExecutionResult(
                        Allowed: false,
                        BlockedErrorMessage: $"客户端钩子 [{stage}] 拦截了本次操作 (退出码 {exitCode}):\n{detail}",
                        Warnings: warnings);
                }
            }

            return new ClientHookExecutionResult(true, null, warnings);
        }
        finally
        {
            try { if (File.Exists(pathListFile)) File.Delete(pathListFile); } catch { }
            try { if (File.Exists(msgFile)) File.Delete(msgFile); } catch { }
        }
    }

    /// <summary>
    /// Resolves Windows-specific `.bat`/`.cmd`/`.exe` hook paths to sibling `.sh`/`.py`/`.js` scripts on macOS/Linux (FR-08-02).
    /// </summary>
    public static string? ResolveCrossPlatformCommand(
        string commandLine,
        string workingCopyRoot,
        bool allowGracefulDegradeOnUnix,
        out string? warningMessage)
    {
        warningMessage = null;
        var trimmed = commandLine.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return null;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return trimmed;

        // Extract first executable token on macOS / Linux
        string exeToken;
        string restArgs = string.Empty;
        if (trimmed.StartsWith('"'))
        {
            var closeIdx = trimmed.IndexOf('"', 1);
            if (closeIdx > 0)
            {
                exeToken = trimmed[1..closeIdx];
                restArgs = trimmed[(closeIdx + 1)..];
            }
            else
            {
                exeToken = trimmed.Trim('"');
            }
        }
        else
        {
            var spIdx = trimmed.IndexOf(' ');
            if (spIdx > 0)
            {
                exeToken = trimmed[..spIdx];
                restArgs = trimmed[spIdx..];
            }
            else
            {
                exeToken = trimmed;
            }
        }

        var normalizedRel = exeToken.Replace('\\', '/');
        var ext = Path.GetExtension(normalizedRel).ToLowerInvariant();
        if (ext is ".bat" or ".cmd" or ".exe" or ".vbs")
        {
            var candidateFull = Path.IsPathRooted(normalizedRel)
                ? normalizedRel
                : Path.Combine(workingCopyRoot, normalizedRel);
            var dir = Path.GetDirectoryName(candidateFull) ?? workingCopyRoot;
            var stem = Path.GetFileNameWithoutExtension(candidateFull);

            foreach (var (altExt, runner) in new[]
                     {
                         (".sh", "/bin/sh"),
                         (".py", "python3"),
                         (".js", "node"),
                         ("", "")
                     })
            {
                var sibling = Path.Combine(dir, stem + altExt);
                if (File.Exists(sibling))
                {
                    warningMessage = $"已自动将 Windows 钩子 `{Path.GetFileName(normalizedRel)}` 映射为跨平台脚本 `{Path.GetFileName(sibling)}`。";
                    return string.IsNullOrEmpty(runner)
                        ? $"\"{sibling}\"{restArgs}"
                        : $"{runner} \"{sibling}\"{restArgs}";
                }
            }

            if (allowGracefulDegradeOnUnix)
            {
                warningMessage = $"检测到存量 Windows 专属钩子 `{exeToken}` 且同目录未找到 `.sh`/`.py` 同名脚本，已按跨平台策略降级跳过。";
                return null;
            }
        }

        return trimmed;
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> ExecuteHookProcessAsync(
        string commandLine,
        string pathListFile,
        string msgFile,
        string workingDirectory,
        CancellationToken ct)
    {
        // Append standard TortoiseSVN hook positional args if placeholders weren't manually embedded
        var fullCmd = commandLine.Contains(pathListFile, StringComparison.OrdinalIgnoreCase)
            ? commandLine
            : $"{commandLine} \"{pathListFile}\" 3 \"{msgFile}\" \"{workingDirectory}\"";

        ProcessStartInfo psi;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            psi = new ProcessStartInfo("cmd.exe", $"/c {fullCmd}")
            {
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
        }
        else
        {
            psi = new ProcessStartInfo("/bin/sh")
            {
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(fullCmd);
        }

        ShellEnvHelper.EnsureEnvironmentHydrated();
        using var proc = Process.Start(psi);
        if (proc is null)
            return (-1, string.Empty, "无法启动客户端钩子进程。");

        var outTask = proc.StandardOutput.ReadToEndAsync(ct);
        var errTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        return (proc.ExitCode, await outTask, await errTask);
    }

    private static string StageToHookKey(ClientHookStage stage) => stage switch
    {
        ClientHookStage.StartCommit => "startcommithook",
        ClientHookStage.CheckCommit => "checkcommithook",
        ClientHookStage.PreCommit => "precommithook",
        ClientHookStage.PostCommit => "postcommithook",
        ClientHookStage.StartUpdate => "startupdatehook",
        ClientHookStage.PreUpdate => "preupdatehook",
        ClientHookStage.PostUpdate => "postupdatehook",
        ClientHookStage.PreLock => "prelockhook",
        ClientHookStage.PostLock => "postlockhook",
        _ => "precommithook"
    };

    private static string GetCurrentOsSuffix()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return "macos";
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return "windows";
        return "linux";
    }
}
