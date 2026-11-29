using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using CrossSvn.Core.Models;

namespace CrossSvn.Core.Platform;

/// <summary>
/// Handles UTF-8 NFC/NFD normalization, macOS Package bundle detection, and system junk filtering.
/// </summary>
public static class PathNormalizer
{
    private static readonly HashSet<string> MacPackageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".app", ".xcodeproj", ".xcworkspace", ".sketch", ".rtfd", ".bundle", ".playground", ".pages", ".numbers", ".key"
    };

    private static readonly HashSet<string> ExactJunkNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".DS_Store", "Thumbs.db", "Desktop.ini", "Icon\r"
    };

    public static string NormalizeToNfc(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        return value.IsNormalized(NormalizationForm.FormC)
            ? value
            : value.Normalize(NormalizationForm.FormC);
    }

    /// <summary>
    /// Ensures a newly created local file/directory uses UTF-8 NFC naming on disk (prevents macOS NFD vs Windows NFC SVN conflict).
    /// </summary>
    public static string EnsureDiskNameNormalizedNfc(string fullPath)
    {
        var fileName = Path.GetFileName(fullPath);
        if (string.IsNullOrEmpty(fileName) || fileName.IsNormalized(NormalizationForm.FormC))
            return fullPath;

        var parent = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(parent)) return fullPath;

        var nfcPath = Path.Combine(parent, fileName.Normalize(NormalizationForm.FormC));
        try
        {
            if (File.Exists(fullPath) && !string.Equals(fullPath, nfcPath, StringComparison.Ordinal))
            {
                var tempPath = fullPath + ".xsvn_nfc_tmp";
                File.Move(fullPath, tempPath);
                File.Move(tempPath, nfcPath);
                return nfcPath;
            }
            if (Directory.Exists(fullPath) && !string.Equals(fullPath, nfcPath, StringComparison.Ordinal))
            {
                var tempPath = fullPath + ".xsvn_nfc_tmp";
                Directory.Move(fullPath, tempPath);
                Directory.Move(tempPath, nfcPath);
                return nfcPath;
            }
        }
        catch
        {
            // Keep original path if locked by another process.
        }
        return nfcPath;
    }

    public static bool IsMacOsPackage(string path)
    {
        var ext = Path.GetExtension(path);
        return !string.IsNullOrEmpty(ext) && MacPackageExtensions.Contains(ext) && Directory.Exists(path);
    }

    public static bool IsSystemJunk(string path)
    {
        var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrEmpty(name)) return false;
        return ExactJunkNames.Contains(name) || name.StartsWith("._", StringComparison.Ordinal);
    }

    public static bool IsImageAsset(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".gif" or ".tga" or ".psd";
    }
}

/// <summary>
/// Moves discarded local files/directories (including macOS Packages) to OS native Trash/Recycle Bin (FR-03-02, FR-02-03, FR-04-01).
/// Never silently deletes user modifications; falls back to ~/.crosssvn/trash-backup if native Trash is unavailable.
/// </summary>
public static class TrashService
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCTW
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW lpFileOp);

    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOERRORUI = 0x0400;

    /// <summary>
    /// Copies or moves a modified file/directory into the OS Trash (or safe backup folder) before SVN overwrites/reverts it.
    /// When <paramref name="keepSourceForSvnRevert"/> is true, copies a snapshot into Trash/Backup so `svn revert` can still restore the working file cleanly.
    /// </summary>
    public static string? BackupOrTrash(string fullPath, bool keepSourceForSvnRevert = false, string? overrideTrashDir = null)
    {
        if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
            return null;

        if (!string.IsNullOrEmpty(overrideTrashDir) || keepSourceForSvnRevert)
        {
            return CopyOrMoveToManagedTrash(fullPath, copyOnly: keepSourceForSvnRevert, overrideTrashDir);
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            try
            {
                var op = new SHFILEOPSTRUCTW
                {
                    wFunc = FO_DELETE,
                    pFrom = fullPath + "\0\0",
                    fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI
                };
                var rc = SHFileOperationW(ref op);
                if (rc == 0 && !op.fAnyOperationsAborted && !File.Exists(fullPath) && !Directory.Exists(fullPath))
                {
                    return "WindowsRecycleBin";
                }
            }
            catch
            {
                // Fall through to managed backup trash.
            }
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            var userTrash = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".Trash");
            if (Directory.Exists(userTrash))
            {
                return MoveWithUniqueName(fullPath, userTrash);
            }
        }
        else
        {
            var xdgData = Environment.GetEnvironmentVariable("XDG_DATA_HOME")
                          ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
            var trashFiles = Path.Combine(xdgData, "Trash", "files");
            var trashInfo = Path.Combine(xdgData, "Trash", "info");
            try
            {
                Directory.CreateDirectory(trashFiles);
                Directory.CreateDirectory(trashInfo);
                var dest = MoveWithUniqueName(fullPath, trashFiles);
                var infoPath = Path.Combine(trashInfo, Path.GetFileName(dest) + ".trashinfo");
                var escapedPath = string.Join("/", fullPath.Split('/').Select(Uri.EscapeDataString));
                File.WriteAllText(infoPath,
                    $"[Trash Info]\nPath={escapedPath}\nDeletionDate={DateTime.Now:yyyy-MM-ddTHH:mm:ss}\n",
                    Encoding.UTF8);
                return dest;
            }
            catch
            {
                // Fall through to managed backup trash.
            }
        }

        return CopyOrMoveToManagedTrash(fullPath, copyOnly: false, overrideTrashDir: null);
    }

    private static string CopyOrMoveToManagedTrash(string fullPath, bool copyOnly, string? overrideTrashDir)
    {
        var trashRoot = overrideTrashDir ?? GetDefaultBackupTrashDir();
        Directory.CreateDirectory(trashRoot);

        var name = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
        var targetPath = Path.Combine(trashRoot, $"{timestamp}_{name}");
        int suffix = 1;
        while (File.Exists(targetPath) || Directory.Exists(targetPath))
        {
            targetPath = Path.Combine(trashRoot, $"{timestamp}_{suffix++}_{name}");
        }

        if (File.Exists(fullPath))
        {
            if (copyOnly)
            {
                File.Copy(fullPath, targetPath, overwrite: true);
                // Also try placing a copy into macOS ~/.Trash or Linux Trash if available so user sees it right in Finder Trash!
                TryMirrorToNativeUserTrash(targetPath, name);
            }
            else
            {
                File.Move(fullPath, targetPath);
            }
        }
        else if (Directory.Exists(fullPath))
        {
            if (copyOnly)
            {
                CopyDirectoryRecursive(fullPath, targetPath);
            }
            else
            {
                try
                {
                    Directory.Move(fullPath, targetPath);
                }
                catch
                {
                    CopyDirectoryRecursive(fullPath, targetPath);
                    Directory.Delete(fullPath, recursive: true);
                }
            }
        }

        return targetPath;
    }

    private static void TryMirrorToNativeUserTrash(string snapshotFile, string originalName)
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                var macTrash = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".Trash");
                if (Directory.Exists(macTrash))
                {
                    var dest = Path.Combine(macTrash, $"{Path.GetFileNameWithoutExtension(originalName)} (Reverted {DateTime.Now:HH-mm-ss}){Path.GetExtension(originalName)}");
                    File.Copy(snapshotFile, dest, overwrite: true);
                }
            }
        }
        catch
        {
            // Non-critical mirror.
        }
    }

    private static string MoveWithUniqueName(string sourcePath, string targetDirectory)
    {
        var name = Path.GetFileName(sourcePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var dest = Path.Combine(targetDirectory, name);
        if (File.Exists(dest) || Directory.Exists(dest))
        {
            var stem = Path.GetFileNameWithoutExtension(name);
            var ext = Path.GetExtension(name);
            dest = Path.Combine(targetDirectory, $"{stem}_{DateTime.Now:HHmmss_fff}{ext}");
        }

        if (File.Exists(sourcePath))
            File.Move(sourcePath, dest);
        else
            Directory.Move(sourcePath, dest);

        return dest;
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            var name = Path.GetFileName(file);
            if (name.Equals(".svn", StringComparison.OrdinalIgnoreCase)) continue;
            File.Copy(file, Path.Combine(destDir, name), overwrite: true);
        }
        foreach (var dir in Directory.EnumerateDirectories(sourceDir))
        {
            var name = Path.GetFileName(dir);
            if (name.Equals(".svn", StringComparison.OrdinalIgnoreCase)) continue;
            CopyDirectoryRecursive(dir, Path.Combine(destDir, name));
        }
    }

    public static string GetDefaultBackupTrashDir()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".crosssvn",
            "trash-backup");
    }
}

/// <summary>
/// Cross-platform OS file shell actions: Open with default app, Open With dialog, and Explore/Reveal in file manager.
/// </summary>
public static class ShellFileLauncher
{
    public static bool OpenWithDefaultApp(string fullPath)
    {
        if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
            return false;

        try
        {
            var normalized = Path.GetFullPath(fullPath);
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Process.Start(new ProcessStartInfo(normalized) { UseShellExecute = true });
                return true;
            }
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                var psi = new ProcessStartInfo("open") { UseShellExecute = false };
                psi.ArgumentList.Add(normalized);
                Process.Start(psi);
                return true;
            }
            else
            {
                var psi = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
                psi.ArgumentList.Add(normalized);
                Process.Start(psi);
                return true;
            }
        }
        catch
        {
            return false;
        }
    }

    public static bool OpenWithChooser(string fullPath)
    {
        if (!File.Exists(fullPath))
            return false;

        try
        {
            var normalized = Path.GetFullPath(fullPath);
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                // Win32 OpenAs_RunDLL expects the raw unquoted path after the comma+space
                Process.Start(new ProcessStartInfo("rundll32.exe")
                {
                    Arguments = $"shell32.dll,OpenAs_RunDLL {normalized}",
                    UseShellExecute = false
                });
                return true;
            }
            return OpenWithDefaultApp(normalized);
        }
        catch
        {
            return false;
        }
    }

    public static bool RevealInFileManager(string fullPath)
    {
        try
        {
            var normalized = Path.GetFullPath(fullPath);
            bool targetExists = File.Exists(normalized) || Directory.Exists(normalized);

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                if (targetExists)
                {
                    Process.Start(new ProcessStartInfo("explorer.exe")
                    {
                        Arguments = $"/select,\"{normalized}\"",
                        UseShellExecute = false
                    });
                    return true;
                }

                var existingDir = FindExistingAncestorDirectory(normalized);
                if (!string.IsNullOrEmpty(existingDir))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe")
                    {
                        Arguments = $"\"{existingDir}\"",
                        UseShellExecute = false
                    });
                    return true;
                }
                return false;
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                var psi = new ProcessStartInfo("open") { UseShellExecute = false };
                if (targetExists)
                {
                    psi.ArgumentList.Add("-R");
                    psi.ArgumentList.Add(normalized);
                }
                else
                {
                    var existingDir = FindExistingAncestorDirectory(normalized);
                    if (string.IsNullOrEmpty(existingDir)) return false;
                    psi.ArgumentList.Add(existingDir);
                }
                Process.Start(psi);
                return true;
            }

            var linuxDir = Directory.Exists(normalized)
                ? normalized
                : FindExistingAncestorDirectory(normalized);
            if (string.IsNullOrEmpty(linuxDir)) return false;
            var xdgPsi = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
            xdgPsi.ArgumentList.Add(linuxDir);
            Process.Start(xdgPsi);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? FindExistingAncestorDirectory(string path)
    {
        var cur = Path.GetDirectoryName(path);
        while (!string.IsNullOrEmpty(cur))
        {
            if (Directory.Exists(cur))
                return cur;
            cur = Path.GetDirectoryName(cur);
        }
        return null;
    }
}

/// <summary>
/// Hydrates PATH and SSH_AUTH_SOCK on macOS/Linux GUI processes launched from Finder (FR-08-05).
/// </summary>
public static class ShellEnvHelper
{
    private static bool _hydrated;

    public static void EnsureEnvironmentHydrated()
    {
        if (_hydrated || RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            _hydrated = true;
            return;
        }

        _hydrated = true;
        try
        {
            var shell = Environment.GetEnvironmentVariable("SHELL");
            if (string.IsNullOrWhiteSpace(shell)) shell = "/bin/zsh";
            if (!File.Exists(shell)) shell = "/bin/bash";

            var psi = new ProcessStartInfo(shell)
            {
                Arguments = "-l -c \"env\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc is null) return;
            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(1500);

            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var idx = line.IndexOf('=');
                if (idx <= 0) continue;
                var key = line[..idx].Trim();
                var val = line[(idx + 1)..].Trim();
                if (key is "PATH" or "SSH_AUTH_SOCK" or "LANG" or "LC_ALL")
                {
                    if (!string.IsNullOrEmpty(val))
                        Environment.SetEnvironmentVariable(key, val);
                }
            }
        }
        catch
        {
            // Fallback: append Homebrew Apple Silicon & Intel paths on macOS.
            var curPath = Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin";
            if (!curPath.Contains("/opt/homebrew/bin"))
                Environment.SetEnvironmentVariable("PATH", $"/opt/homebrew/bin:/usr/local/bin:{curPath}");
        }
    }
}

/// <summary>
/// Cross-platform pre-commit lint checks (FR-03-01): system junk, shell script CRLF / missing svn:executable, Switched dirs.
/// </summary>
public static class PreCommitLintService
{
    private static readonly HashSet<string> ShellScriptExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".sh", ".command", ".bash", ".zsh"
    };

    public static IReadOnlyList<PreCommitWarning> Inspect(IEnumerable<SvnStatusEntry> entries)
    {
        var warnings = new List<PreCommitWarning>();

        foreach (var entry in entries)
        {
            if (entry.IsSystemJunk)
            {
                warnings.Add(new PreCommitWarning(
                    "SYS_JUNK",
                    entry.FullPath,
                    $"检测到系统元数据垃圾文件 ({Path.GetFileName(entry.FullPath)})，已默认取消勾选以防污染仓库。",
                    IsBlocking: false,
                    CanAutoFix: false));
            }

            if (entry.IsSwitched)
            {
                warnings.Add(new PreCommitWarning(
                    "SWITCHED_PATH",
                    entry.FullPath,
                    "该路径处于 Switched（已切换分支）状态，请确认目标分支无误后再提交！",
                    IsBlocking: false,
                    CanAutoFix: false));
            }

            if (entry.ItemStatus == SvnItemStatus.External)
            {
                warnings.Add(new PreCommitWarning(
                    "EXTERNAL_REPO",
                    entry.FullPath,
                    "检测到 svn:externals 外部引用目录，跨仓库修改将自动拆分为独立提交步骤。",
                    IsBlocking: false,
                    CanAutoFix: false));
            }

            var fileName = Path.GetFileName(entry.FullPath);
            bool isShellScript = ShellScriptExtensions.Contains(entry.Extension) ||
                                 fileName.Equals("gradlew", StringComparison.OrdinalIgnoreCase);

            if (isShellScript && File.Exists(entry.FullPath) &&
                entry.ItemStatus is SvnItemStatus.Added or SvnItemStatus.Unversioned or SvnItemStatus.Modified)
            {
                try
                {
                    var bytes = File.ReadAllBytes(entry.FullPath);
                    bool hasCrLf = false;
                    for (int i = 0; i < bytes.Length - 1; i++)
                    {
                        if (bytes[i] == '\r' && bytes[i + 1] == '\n')
                        {
                            hasCrLf = true;
                            break;
                        }
                    }

                    if (hasCrLf)
                    {
                        warnings.Add(new PreCommitWarning(
                            "SCRIPT_CRLF",
                            entry.FullPath,
                            $"跨平台脚本 {fileName} 包含 Windows CRLF 换行符，macOS/Linux 执行将报错，建议一键转换为 LF。",
                            IsBlocking: false,
                            CanAutoFix: true));
                    }

                    if (entry.ItemStatus is SvnItemStatus.Added or SvnItemStatus.Unversioned)
                    {
                        warnings.Add(new PreCommitWarning(
                            "SCRIPT_EXEC_PROP",
                            entry.FullPath,
                            $"新增脚本 {fileName} 建议自动附加 svn:executable 可执行权限属性。",
                            IsBlocking: false,
                            CanAutoFix: true));
                    }
                }
                catch
                {
                    // Ignore unreadable locked file during static lint.
                }
            }
        }

        return warnings;
    }

    public static void ConvertCrLfToLf(string filePath)
    {
        if (!File.Exists(filePath)) return;
        var content = File.ReadAllText(filePath, Encoding.UTF8);
        var normalized = content.Replace("\r\n", "\n");
        File.WriteAllText(filePath, normalized, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }
}
