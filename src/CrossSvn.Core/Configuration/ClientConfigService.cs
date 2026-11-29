using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CrossSvn.Core.Models;
using CrossSvn.Core.Platform;

namespace CrossSvn.Core.Configuration;

public sealed class RegisteredWorkingCopy
{
    public string Path { get; set; } = string.Empty;
    public string Alias { get; set; } = string.Empty;
    public string RepositoryUrl { get; set; } = string.Empty;
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.Now;
}

public sealed class ExternalToolRule
{
    public string Extension { get; set; } = "*";
    public string DiffCommand { get; set; } = string.Empty;
    public string MergeCommand { get; set; } = string.Empty;
}

public sealed class CrossSvnSettings
{
    public string SvnExecutablePath { get; set; } = "svn";
    public CacheRunMode CacheMode { get; set; } = CacheRunMode.RealtimeDaemon;
    public bool SafeRevertToTrash { get; set; } = true;
    public int DefaultCloseOnEnd { get; set; } = 0;
    public string Language { get; set; } = "zh-CN";
    public string ThemeMode { get; set; } = "System"; // System, Light, Dark
    public string ProxyHost { get; set; } = string.Empty;
    public int ProxyPort { get; set; }
    public string SshPrivateKeyPath { get; set; } = string.Empty;
    public List<RegisteredWorkingCopy> WorkingCopies { get; set; } = [];
    public List<string> RecentCommitMessages { get; set; } = [];
    public List<string> RecentRepositoryUrls { get; set; } = [];
    public List<string> GlobalIgnorePatterns { get; set; } = [".DS_Store", "._*", "Thumbs.db", "Desktop.ini", "*.tmp", "*.bak"];
    public List<ExternalToolRule> ExternalTools { get; set; } = [];
    public List<string> TrustedSshHostFingerprints { get; set; } = [];
    public List<ClientHookRule> ClientHooks { get; set; } = [];
    public List<WatchedRepoTarget> WatchedTargets { get; set; } = [];
    public int MonitorPollMinutes { get; set; } = 5;
    public bool EnableTrayMonitor { get; set; }
    public bool EnableMultiRepoColorBadge { get; set; } = true;
    public bool PreferExternalDiffTool { get; set; }
}

public sealed class ClientConfigService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public string ConfigDirectory { get; }
    public string ConfigFilePath => Path.Combine(ConfigDirectory, "config.json");
    public CrossSvnSettings Current { get; private set; } = new();
    private DateTime _lastKnownDiskWriteUtc;

    public ClientConfigService(string? customConfigDirectory = null)
    {
        ConfigDirectory = customConfigDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".crosssvn");
        Directory.CreateDirectory(ConfigDirectory);
        Load();
    }

    public void Load()
    {
        if (!File.Exists(ConfigFilePath))
        {
            Save();
            return;
        }

        try
        {
            var json = File.ReadAllText(ConfigFilePath, Encoding.UTF8);
            Current = JsonSerializer.Deserialize<CrossSvnSettings>(json, JsonOptions) ?? new CrossSvnSettings();
            DeduplicateWorkingCopies();
            _lastKnownDiskWriteUtc = File.GetLastWriteTimeUtc(ConfigFilePath);
        }
        catch
        {
            Current = new CrossSvnSettings();
        }
    }

    /// <summary>
    /// Reloads `config.json` if another `CrossSVN` process (e.g. Settings window) updated it on disk.
    /// </summary>
    public void ReloadIfChangedOnDisk()
    {
        try
        {
            if (!File.Exists(ConfigFilePath)) return;
            var writeUtc = File.GetLastWriteTimeUtc(ConfigFilePath);
            if (writeUtc > _lastKnownDiskWriteUtc)
                Load();
        }
        catch
        {
            // Ignore transient read race
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(ConfigDirectory);
        var json = JsonSerializer.Serialize(Current, JsonOptions);
        File.WriteAllText(ConfigFilePath, json, Encoding.UTF8);
        try { _lastKnownDiskWriteUtc = File.GetLastWriteTimeUtc(ConfigFilePath); } catch { }
    }

    public void ExportTo(string destinationJsonPath)
    {
        var json = JsonSerializer.Serialize(Current, JsonOptions);
        File.WriteAllText(destinationJsonPath, json, Encoding.UTF8);
    }

    public void ImportFrom(string sourceJsonPath)
    {
        var json = File.ReadAllText(sourceJsonPath, Encoding.UTF8);
        var loaded = JsonSerializer.Deserialize<CrossSvnSettings>(json, JsonOptions);
        if (loaded is not null)
        {
            Current = loaded;
            Save();
        }
    }

    public void AddRecentCommitMessage(string message)
    {
        var trimmed = message.Trim();
        if (string.IsNullOrEmpty(trimmed)) return;

        Current.RecentCommitMessages.RemoveAll(m => string.Equals(m, trimmed, StringComparison.Ordinal));
        Current.RecentCommitMessages.Insert(0, trimmed);
        if (Current.RecentCommitMessages.Count > 20)
            Current.RecentCommitMessages.RemoveRange(20, Current.RecentCommitMessages.Count - 20);
        Save();
    }

    public void AddRecentRepositoryUrl(string url)
    {
        var trimmed = url.Trim();
        if (string.IsNullOrEmpty(trimmed)) return;

        Current.RecentRepositoryUrls.RemoveAll(u => string.Equals(u, trimmed, StringComparison.OrdinalIgnoreCase));
        Current.RecentRepositoryUrls.Insert(0, trimmed);
        if (Current.RecentRepositoryUrls.Count > 30)
            Current.RecentRepositoryUrls.RemoveRange(30, Current.RecentRepositoryUrls.Count - 30);
        Save();
    }

    public void RegisterWorkingCopy(string wcPath, string repoUrl = "")
    {
        var full = NormalizeWcPath(wcPath);
        var existing = Current.WorkingCopies.FirstOrDefault(w =>
            string.Equals(NormalizeWcPath(w.Path), full, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            Current.WorkingCopies.Add(new RegisteredWorkingCopy
            {
                Path = full,
                Alias = Path.GetFileName(full),
                RepositoryUrl = repoUrl,
                AddedAt = DateTimeOffset.Now
            });
        }
        else
        {
            existing.Path = full;
            if (!string.IsNullOrEmpty(repoUrl))
                existing.RepositoryUrl = repoUrl;
        }
        Save();
    }

    private void DeduplicateWorkingCopies()
    {
        var map = new Dictionary<string, RegisteredWorkingCopy>(StringComparer.OrdinalIgnoreCase);
        foreach (var wc in Current.WorkingCopies)
        {
            var norm = NormalizeWcPath(wc.Path);
            if (!map.TryGetValue(norm, out var prev))
            {
                wc.Path = norm;
                map[norm] = wc;
            }
            else if (string.IsNullOrEmpty(prev.RepositoryUrl) && !string.IsNullOrEmpty(wc.RepositoryUrl))
            {
                prev.RepositoryUrl = wc.RepositoryUrl;
            }
        }
        Current.WorkingCopies = map.Values.ToList();
    }

    public static string NormalizeWcPath(string wcPath)
    {
        var full = Path.GetFullPath(wcPath);
        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            return full;
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}

/// <summary>
/// OS-native encrypted credential store: macOS Keychain (`security`), Windows DPAPI (`crypt32.dll`), Linux `secret-tool` (FR-08-05).
/// </summary>
public sealed class CredentialStore
{
    private readonly string _vaultDir;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public CredentialStore(string? baseConfigDir = null)
    {
        _vaultDir = Path.Combine(
            baseConfigDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".crosssvn"),
            "vault");
        Directory.CreateDirectory(_vaultDir);
    }

    public void SaveCredential(string realmOrRepoRoot, string username, string password)
    {
        if (string.IsNullOrWhiteSpace(realmOrRepoRoot) || string.IsNullOrWhiteSpace(username))
            return;

        var normalized = realmOrRepoRoot.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(normalized))
            normalized = realmOrRepoRoot.Trim();

        SaveCredentialExact(normalized, username, password);

        // Also store under server origin (scheme://host[:port]) so sibling paths/branches on the same SVN server
        // share the saved credential automatically while still allowing per-path overrides to take precedence.
        var origin = TryExtractOriginKey(normalized);
        if (!string.IsNullOrEmpty(origin) && !string.Equals(origin, normalized, StringComparison.OrdinalIgnoreCase))
        {
            SaveCredentialExact(origin, username, password);
        }
    }

    public (string Username, string Password)? GetCredential(string realmOrRepoRoot)
    {
        if (string.IsNullOrWhiteSpace(realmOrRepoRoot))
            return null;

        foreach (var candidateKey in EnumerateLookupKeys(realmOrRepoRoot))
        {
            var found = GetCredentialExact(candidateKey);
            if (found is not null)
                return found;
        }
        return null;
    }

    public void DeleteCredential(string realmOrRepoRoot)
    {
        if (string.IsNullOrWhiteSpace(realmOrRepoRoot))
            return;

        foreach (var candidateKey in EnumerateLookupKeys(realmOrRepoRoot))
        {
            var keyFile = GetVaultFilePath(candidateKey);
            if (File.Exists(keyFile))
            {
                try { File.Delete(keyFile); } catch { }
            }
        }
    }

    private void SaveCredentialExact(string key, string username, string password)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            if (TrySaveMacKeychain(key, username, password))
                return;
        }

        var payload = JsonSerializer.Serialize(new StoredSecret(username, password));
        var plainBytes = Encoding.UTF8.GetBytes(payload);
        var keyFile = GetVaultFilePath(key);

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var encrypted = ProtectDpapi(plainBytes);
            File.WriteAllBytes(keyFile, encrypted);
        }
        else
        {
            File.WriteAllBytes(keyFile, Convert.ToBase64String(plainBytes).Select(c => (byte)c).ToArray());
            try
            {
                File.SetUnixFileMode(keyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch { }
        }
    }

    private (string Username, string Password)? GetCredentialExact(string key)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            var macCred = TryReadMacKeychain(key);
            if (macCred is not null) return macCred;
        }

        var keyFile = GetVaultFilePath(key);
        if (!File.Exists(keyFile)) return null;

        try
        {
            var raw = File.ReadAllBytes(keyFile);
            byte[] plainBytes = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? UnprotectDpapi(raw)
                : Convert.FromBase64String(Encoding.ASCII.GetString(raw));

            var secret = JsonSerializer.Deserialize<StoredSecret>(Encoding.UTF8.GetString(plainBytes));
            return secret is null ? null : (secret.Username, secret.Password);
        }
        catch
        {
            return null;
        }
    }

    public static string? TryExtractOriginKey(string realmOrUrl)
    {
        if (string.IsNullOrWhiteSpace(realmOrUrl))
            return null;

        var trimmed = realmOrUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return null;

        if (uri.Scheme is not ("http" or "https" or "svn" or "svn+ssh"))
            return null;

        return uri.IsDefaultPort
            ? $"{uri.Scheme.ToLowerInvariant()}://{uri.Host.ToLowerInvariant()}"
            : $"{uri.Scheme.ToLowerInvariant()}://{uri.Host.ToLowerInvariant()}:{uri.Port}";
    }

    private static IEnumerable<string> EnumerateLookupKeys(string realmOrRepoRoot)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var raw = realmOrRepoRoot.Trim();
        var trimmed = raw.TrimEnd('/');
        if (trimmed.Length > 0 && seen.Add(trimmed))
            yield return trimmed;
        if (raw.Length > 0 && seen.Add(raw))
            yield return raw;

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https" or "svn" or "svn+ssh")
        {
            var origin = TryExtractOriginKey(trimmed);
            var absPath = uri.AbsolutePath.TrimEnd('/');
            while (!string.IsNullOrEmpty(absPath) && !string.IsNullOrEmpty(origin))
            {
                var lastSlash = absPath.LastIndexOf('/');
                if (lastSlash <= 0) break;
                absPath = absPath[..lastSlash];
                var parentUrl = origin + absPath;
                if (seen.Add(parentUrl))
                    yield return parentUrl;
            }

            if (!string.IsNullOrEmpty(origin) && seen.Add(origin))
                yield return origin;
        }
    }

    private string GetVaultFilePath(string realm)
    {
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(realm)))[..24];
        return Path.Combine(_vaultDir, $"{hash}.cred");
    }

    private static byte[] ProtectDpapi(byte[] data)
    {
        var inBlob = new DATA_BLOB { cbData = data.Length, pbData = Marshal.AllocHGlobal(data.Length) };
        try
        {
            Marshal.Copy(data, 0, inBlob.pbData, data.Length);
            if (!CryptProtectData(ref inBlob, "CrossSVN", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var outBlob))
                throw new InvalidOperationException("DPAPI CryptProtectData failed");
            try
            {
                var result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally
            {
                LocalFree(outBlob.pbData);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(inBlob.pbData);
        }
    }

    private static byte[] UnprotectDpapi(byte[] encrypted)
    {
        var inBlob = new DATA_BLOB { cbData = encrypted.Length, pbData = Marshal.AllocHGlobal(encrypted.Length) };
        try
        {
            Marshal.Copy(encrypted, 0, inBlob.pbData, encrypted.Length);
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var outBlob))
                throw new InvalidOperationException("DPAPI CryptUnprotectData failed");
            try
            {
                var result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally
            {
                LocalFree(outBlob.pbData);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(inBlob.pbData);
        }
    }

    private static bool TrySaveMacKeychain(string realm, string username, string password)
    {
        try
        {
            var psi = new ProcessStartInfo("/usr/bin/security")
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            psi.ArgumentList.Add("add-generic-password");
            psi.ArgumentList.Add("-U");
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add($"CrossSVN:{realm}");
            psi.ArgumentList.Add("-a");
            psi.ArgumentList.Add(username);
            psi.ArgumentList.Add("-w");
            psi.ArgumentList.Add(password);
            using var proc = Process.Start(psi);
            proc?.WaitForExit(2000);
            return proc?.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static (string Username, string Password)? TryReadMacKeychain(string realm)
    {
        try
        {
            var psi = new ProcessStartInfo("/usr/bin/security")
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            psi.ArgumentList.Add("find-generic-password");
            psi.ArgumentList.Add("-g");
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add($"CrossSVN:{realm}");
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var stdout = proc.StandardOutput.ReadToEnd();
            var stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(2000);
            if (proc.ExitCode != 0) return null;

            string? acct = null;
            foreach (var line in stdout.Split('\n'))
            {
                var idx = line.IndexOf("\"acct\"<blob>=\"", StringComparison.Ordinal);
                if (idx >= 0)
                {
                    var sub = line[(idx + 14)..];
                    var end = sub.IndexOf('"');
                    if (end >= 0) acct = sub[..end];
                }
            }

            string? pwd = null;
            foreach (var line in stderr.Split('\n'))
            {
                if (line.StartsWith("password: \"", StringComparison.Ordinal) && line.TrimEnd().EndsWith('"'))
                {
                    var trimmed = line.TrimEnd();
                    pwd = trimmed[11..^1];
                }
            }

            return acct is not null && pwd is not null ? (acct, pwd) : null;
        }
        catch
        {
            return null;
        }
    }

    private sealed record StoredSecret(string Username, string Password);
}

public sealed record ExternalToolPreset(string DisplayName, string DiffCommand, string MergeCommand);

/// <summary>
/// Launches configured external Diff / Merge tools with TortoiseSVN placeholder substitution (FR-08-03).
/// </summary>
public static class ExternalDiffLauncher
{
    public static IReadOnlyList<ExternalToolPreset> Presets { get; } =
    [
        new("VS Code (跨平台免费)", "code --diff %base %mine", "code --wait --merge %mine %theirs %base %merged"),
        new("Beyond Compare (Win/Mac/Linux)", "bcompare %base %mine", "bcompare %mine %theirs %base %merged"),
        new("Meld (跨平台开源)", "meld %base %mine", "meld %mine %base %theirs --output %merged"),
        new("P4Merge (跨平台免费)", "p4merge %base %mine", "p4merge %base %theirs %mine %merged"),
        new("KDiff3 (跨平台开源)", "kdiff3 %base %mine", "kdiff3 %base %mine %theirs -o %merged"),
        new("Kaleidoscope (macOS)", "ksdiff %base %mine", "ksdiff --merge --output %merged --base %base -- %mine %theirs")
    ];

    public static bool HasDiffRule(CrossSvnSettings settings, string filePath)
    {
        var ext = Path.GetExtension(filePath);
        return settings.ExternalTools.Any(r =>
            (string.Equals(r.Extension, ext, StringComparison.OrdinalIgnoreCase) || r.Extension == "*") &&
            !string.IsNullOrWhiteSpace(r.DiffCommand));
    }

    public static bool HasMergeRule(CrossSvnSettings settings, string filePath)
    {
        var ext = Path.GetExtension(filePath);
        return settings.ExternalTools.Any(r =>
            (string.Equals(r.Extension, ext, StringComparison.OrdinalIgnoreCase) || r.Extension == "*") &&
            !string.IsNullOrWhiteSpace(r.MergeCommand));
    }

    public static bool TryLaunchDiff(
        CrossSvnSettings settings,
        string filePath,
        string baseFilePath,
        string mineFilePath,
        string baseTitle = "Base",
        string mineTitle = "Working Copy")
    {
        var ext = Path.GetExtension(filePath);
        var rule = settings.ExternalTools.FirstOrDefault(r =>
                       string.Equals(r.Extension, ext, StringComparison.OrdinalIgnoreCase) &&
                       !string.IsNullOrWhiteSpace(r.DiffCommand))
                   ?? settings.ExternalTools.FirstOrDefault(r =>
                       r.Extension == "*" && !string.IsNullOrWhiteSpace(r.DiffCommand));

        if (rule is null) return false;

        var cmdLine = rule.DiffCommand
            .Replace("%base", $"\"{baseFilePath}\"")
            .Replace("%mine", $"\"{mineFilePath}\"")
            .Replace("%bname", $"\"{baseTitle}\"")
            .Replace("%yname", $"\"{mineTitle}\"");

        return StartDetachedCommand(cmdLine);
    }

    public static bool TryLaunchMerge(
        CrossSvnSettings settings,
        string mergedFilePath,
        string baseFilePath,
        string mineFilePath,
        string theirsFilePath)
    {
        var ext = Path.GetExtension(mergedFilePath);
        var rule = settings.ExternalTools.FirstOrDefault(r =>
                       string.Equals(r.Extension, ext, StringComparison.OrdinalIgnoreCase) &&
                       !string.IsNullOrWhiteSpace(r.MergeCommand))
                   ?? settings.ExternalTools.FirstOrDefault(r =>
                       r.Extension == "*" && !string.IsNullOrWhiteSpace(r.MergeCommand));

        if (rule is null) return false;

        var cmdLine = rule.MergeCommand
            .Replace("%base", $"\"{baseFilePath}\"")
            .Replace("%mine", $"\"{mineFilePath}\"")
            .Replace("%theirs", $"\"{theirsFilePath}\"")
            .Replace("%merged", $"\"{mergedFilePath}\"");

        return StartDetachedCommand(cmdLine);
    }

    private static bool StartDetachedCommand(string commandLine)
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                // `/s /c "..."` preserves inner quotes around exe paths containing spaces (e.g. `"C:\Program Files\Beyond Compare 4\BCompare.exe" "a" "b"`)
                Process.Start(new ProcessStartInfo("cmd.exe", $"/s /c \"{commandLine}\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
            }
            else
            {
                var psi = new ProcessStartInfo("/bin/sh")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false
                };
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(commandLine);
                Process.Start(psi);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }
}
