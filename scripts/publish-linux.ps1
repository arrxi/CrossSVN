<#
.SYNOPSIS
    一键交叉编译并打包 CrossSVN Linux 平台独立发行包与原生安装程序（免安装 .NET 运行时）。
    支持目标：linux-x64。

    默认同时输出免安装便携归档与原生安装程序（可通过 -SkipInstaller 仅打便携包）：
      • Linux (linux-x64) : CrossSVN-Setup-linux-x64.run (单文件自解压图形/CLI 安装包)
                          + CrossSVN-Setup-linux-x64.deb (Debian/Ubuntu/Deepin 原生包)
                          + CrossSVN-linux-x64.tar.gz

.EXAMPLE
    # Windows 上一键交叉编译并生成 Linux 便携包 + .run/.deb 安装程序
    powershell -ExecutionPolicy Bypass -File .\scripts\publish-linux.ps1

    # Linux / macOS 上通过 PowerShell 7 (pwsh) 打包
    pwsh -File ./scripts/publish-linux.ps1
#>
param(
    [string[]]$Targets = @("linux-x64"),
    [string]$Configuration = "Release",
    [string]$OutputRoot = "dist",
    [switch]$SkipInstaller
)

# Auto-restore UTF-8 BOM only on Windows PowerShell 5.1 (Desktop edition) if an editor saved without BOM
if ($PSVersionTable.PSEdition -eq "Desktop" -and $PSCommandPath -and (Test-Path -LiteralPath $PSCommandPath)) {
    $rawHead = [System.IO.File]::ReadAllBytes($PSCommandPath)
    if ($rawHead.Length -ge 3 -and -not ($rawHead[0] -eq 0xEF -and $rawHead[1] -eq 0xBB -and $rawHead[2] -eq 0xBF)) {
        $utf8Src = [System.IO.File]::ReadAllText($PSCommandPath, [System.Text.Encoding]::UTF8)
        [System.IO.File]::WriteAllText($PSCommandPath, $utf8Src, (New-Object System.Text.UTF8Encoding($true)))
        & $PSCommandPath @PSBoundParameters @args
        exit $LASTEXITCODE
    }
}

$ErrorActionPreference = "Stop"
$IsWinHost = ($PSVersionTable.PSEdition -eq "Desktop") -or ($IsWindows -eq $true)
$IsMacHost = ($IsMacOS -eq $true)

# Locate dotnet CLI (compatible with .NET 8 / 9 / 10+ SDK across Windows, macOS Homebrew/pkg, and Linux)
$DotnetBin = $null
if ($IsMacHost) {
    foreach ($candidate in @(
        "/opt/homebrew/opt/dotnet@8/bin/dotnet",
        "/usr/local/opt/dotnet@8/bin/dotnet",
        "/opt/homebrew/opt/dotnet/bin/dotnet",
        "/usr/local/opt/dotnet/bin/dotnet",
        "/opt/homebrew/bin/dotnet",
        "/usr/local/share/dotnet/dotnet"
    )) {
        if (Test-Path -LiteralPath $candidate) {
            $DotnetBin = $candidate
            $candidateDir = Split-Path -Parent $candidate
            $libexec = Join-Path (Split-Path -Parent $candidateDir) "libexec"
            if (Test-Path -LiteralPath $libexec) { $env:DOTNET_ROOT = $libexec }
            break
        }
    }
}
if (-not $DotnetBin) {
    if (Get-Command "dotnet" -ErrorAction SilentlyContinue) {
        $DotnetBin = "dotnet"
    } else {
        foreach ($fallback in @(
            "/usr/local/share/dotnet/dotnet",
            "/usr/share/dotnet/dotnet",
            (Join-Path $HOME ".dotnet/dotnet")
        )) {
            if ($fallback -and (Test-Path -LiteralPath $fallback)) {
                $DotnetBin = $fallback
                break
            }
        }
    }
}
if (-not $DotnetBin -or -not (Get-Command $DotnetBin -ErrorAction SilentlyContinue)) {
    throw "dotnet SDK not found. Please install .NET 8+ SDK (macOS: brew install dotnet)."
}

$DotnetSdkVerText = (& $DotnetBin --version 2>$null | Out-String).Trim()
$DotnetMajor = 8
if ($DotnetSdkVerText -match '^(\d+)\.') {
    $DotnetMajor = [int]$Matches[1]
}
if ($DotnetMajor -lt 8) {
    throw "Detected .NET SDK $DotnetSdkVerText (< 8.0). Please install .NET 8.0 or newer SDK."
}

# Cross-platform native binary archive & Linux .deb/.run synthesizer (C# 5 compatible for both Windows PowerShell 5.1 and pwsh 7+)
if (-not ("CrossSvnLinuxPackager" -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.IO.Compression;
using System.Text;

public static class CrossSvnLinuxPackager
{
    private static readonly DateTime UnixEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static long GetUnixTimeSeconds()
    {
        return (long)Math.Max(0, (DateTime.UtcNow - UnixEpoch).TotalSeconds);
    }

    // Writes a POSIX ustar (with automatic PAX path extension when >100 UTF-8 bytes) .tar.gz with explicit Unix modes (0755/0644)
    public static void CreatePosixTarGz(
        string outTarGzPath,
        string[] entryPaths,
        string[] diskOrLinkTargets,
        int[] modes,
        int[] types) // 0 = regular file, 2 = symlink, 5 = directory
    {
        long mtime = GetUnixTimeSeconds();
        using (FileStream fs = new FileStream(outTarGzPath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (GZipStream gz = new GZipStream(fs, CompressionLevel.Optimal))
        {
            byte[] copyBuf = new byte[65536];
            for (int i = 0; i < entryPaths.Length; i++)
            {
                string normPath = entryPaths[i].Replace('\\', '/');
                int type = types[i];
                if (type == 5 && !normPath.EndsWith("/"))
                    normPath += "/";

                long size = 0;
                if (type == 0)
                    size = new FileInfo(diskOrLinkTargets[i]).Length;

                string linkTarget = type == 2 ? diskOrLinkTargets[i].Replace('\\', '/') : string.Empty;

                byte[] pathUtf8 = Encoding.UTF8.GetBytes(normPath);
                byte[] linkUtf8 = Encoding.UTF8.GetBytes(linkTarget);
                bool needPax = !IsPureAscii(normPath) || !IsPureAscii(linkTarget) || linkUtf8.Length > 100;

                string ustarName = normPath;
                string ustarPrefix = string.Empty;
                if (!needPax && pathUtf8.Length > 100)
                {
                    if (!TrySplitUstarPath(normPath, out ustarPrefix, out ustarName))
                        needPax = true;
                }

                if (needPax)
                {
                    byte[] paxPayload = BuildPaxPayload(normPath, type == 2 ? linkTarget : null);
                    byte[] paxHdr = BuildUstarHeader("PaxHeaders.0/entry", string.Empty, 420 /*0644*/, 0, 0, paxPayload.Length, mtime, (byte)'x', string.Empty, "root", "root");
                    gz.Write(paxHdr, 0, 512);
                    gz.Write(paxPayload, 0, paxPayload.Length);
                    WriteTarPadding(gz, paxPayload.Length);

                    ustarPrefix = string.Empty;
                    ustarName = ShortAsciiFallback(normPath, i);
                }

                byte typeFlag = type == 5 ? (byte)'5' : (type == 2 ? (byte)'2' : (byte)'0');
                string safeLink = linkUtf8.Length <= 100 && IsPureAscii(linkTarget) ? linkTarget : "symlink";
                byte[] hdr = BuildUstarHeader(ustarName, ustarPrefix, modes[i], 0, 0, size, mtime, typeFlag, safeLink, "root", "root");
                gz.Write(hdr, 0, 512);

                if (type == 0 && size > 0)
                {
                    using (FileStream inFs = new FileStream(diskOrLinkTargets[i], FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        long rem = size;
                        while (rem > 0)
                        {
                            int n = inFs.Read(copyBuf, 0, (int)Math.Min(copyBuf.Length, rem));
                            if (n <= 0) throw new EndOfStreamException("Unexpected EOF while packing " + diskOrLinkTargets[i]);
                            gz.Write(copyBuf, 0, n);
                            rem -= n;
                        }
                    }
                    WriteTarPadding(gz, size);
                }
            }

            byte[] eof = new byte[1024];
            gz.Write(eof, 0, 1024);
        }
    }

    // Writes a standard Debian 2.0 binary package (.deb = Unix ar archive)
    public static void CreateDebPackage(string outDebPath, string controlTarGzPath, string dataTarGzPath)
    {
        long mtime = GetUnixTimeSeconds();
        byte[] debBin = Encoding.ASCII.GetBytes("2.0\n");

        using (FileStream outFs = new FileStream(outDebPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            byte[] magic = Encoding.ASCII.GetBytes("!<arch>\n");
            outFs.Write(magic, 0, magic.Length);

            WriteArMemberBytes(outFs, "debian-binary", mtime, debBin);
            WriteArMemberFile(outFs, "control.tar.gz", mtime, controlTarGzPath);
            WriteArMemberFile(outFs, "data.tar.gz", mtime, dataTarGzPath);
        }
    }

    // Writes a single-file Linux self-extracting .run installer with exact byte offset
    public static void CreateSelfExtractingRun(string outRunPath, string scriptTemplateWithTenZeroPlaceholder, string payloadTarGzPath)
    {
        string normalized = scriptTemplateWithTenZeroPlaceholder.Replace("\r\n", "\n");
        byte[] initialBytes = Encoding.UTF8.GetBytes(normalized);
        string exactOffsetToken = string.Format("10#{0:D10}", initialBytes.Length);
        string finalScript = normalized.Replace("10#0000000000", exactOffsetToken);
        byte[] finalHeader = Encoding.UTF8.GetBytes(finalScript);
        if (finalHeader.Length != initialBytes.Length)
            throw new InvalidOperationException("SFX header byte length mismatch.");

        using (FileStream outFs = new FileStream(outRunPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            outFs.Write(finalHeader, 0, finalHeader.Length);
            using (FileStream payloadFs = new FileStream(payloadTarGzPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                payloadFs.CopyTo(outFs);
            }
        }
    }

    private static void WriteArMemberBytes(Stream outFs, string name, long mtime, byte[] data)
    {
        WriteArHeader(outFs, name, mtime, data.Length);
        outFs.Write(data, 0, data.Length);
        if ((data.Length & 1) == 1)
            outFs.WriteByte((byte)'\n');
    }

    private static void WriteArMemberFile(Stream outFs, string name, long mtime, string filePath)
    {
        long len = new FileInfo(filePath).Length;
        WriteArHeader(outFs, name, mtime, len);
        using (FileStream fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            fs.CopyTo(outFs);
        }
        if ((len & 1) == 1)
            outFs.WriteByte((byte)'\n');
    }

    private static void WriteArHeader(Stream outFs, string name, long mtime, long size)
    {
        string hdr = string.Format(
            "{0,-16}{1,-12}{2,-6}{3,-6}{4,-8}{5,-10}`\n",
            name,
            mtime.ToString(),
            "0",
            "0",
            "100644",
            size.ToString());
        byte[] bytes = Encoding.ASCII.GetBytes(hdr);
        if (bytes.Length != 60)
            throw new InvalidOperationException("Invalid ar header length: " + bytes.Length);
        outFs.Write(bytes, 0, 60);
    }

    private static byte[] BuildUstarHeader(
        string name,
        string prefix,
        int mode,
        int uid,
        int gid,
        long size,
        long mtime,
        byte typeFlag,
        string linkName,
        string uname,
        string gname)
    {
        byte[] block = new byte[512];
        WriteAsciiField(block, 0, 100, name);
        WriteOctalTarField(block, 100, 8, mode & 0xFFF);
        WriteOctalTarField(block, 108, 8, uid);
        WriteOctalTarField(block, 116, 8, gid);
        WriteOctalTarField(block, 124, 12, size);
        WriteOctalTarField(block, 136, 12, mtime);
        for (int i = 148; i < 156; i++) block[i] = (byte)' ';
        block[156] = typeFlag;
        if (!string.IsNullOrEmpty(linkName))
            WriteAsciiField(block, 157, 100, linkName);
        WriteAsciiField(block, 257, 6, "ustar");
        block[263] = (byte)'0';
        block[264] = (byte)'0';
        WriteAsciiField(block, 265, 32, uname);
        WriteAsciiField(block, 297, 32, gname);
        WriteOctalTarField(block, 329, 8, 0);
        WriteOctalTarField(block, 337, 8, 0);
        if (!string.IsNullOrEmpty(prefix))
            WriteAsciiField(block, 345, 155, prefix);

        long sum = 0;
        for (int i = 0; i < 512; i++) sum += block[i];
        string chk = Convert.ToString(sum, 8).PadLeft(6, '0');
        byte[] chkBytes = Encoding.ASCII.GetBytes(chk);
        Buffer.BlockCopy(chkBytes, 0, block, 148, 6);
        block[154] = 0;
        block[155] = (byte)' ';
        return block;
    }

    private static void WriteAsciiField(byte[] buf, int offset, int maxLen, string text)
    {
        byte[] b = Encoding.ASCII.GetBytes(text);
        int len = Math.Min(b.Length, maxLen);
        Buffer.BlockCopy(b, 0, buf, offset, len);
    }

    private static void WriteOctalTarField(byte[] buf, int offset, int fieldLen, long val)
    {
        int digits = fieldLen - 1;
        string s = Convert.ToString(val, 8).PadLeft(digits, '0');
        byte[] b = Encoding.ASCII.GetBytes(s);
        Buffer.BlockCopy(b, b.Length - digits, buf, offset, digits);
        buf[offset + digits] = 0;
    }

    private static void WriteTarPadding(Stream s, long byteLen)
    {
        int rem = (int)(byteLen % 512);
        if (rem != 0)
        {
            byte[] pad = new byte[512 - rem];
            s.Write(pad, 0, pad.Length);
        }
    }

    private static byte[] BuildPaxPayload(string path, string linkPath)
    {
        MemoryStream ms = new MemoryStream();
        AppendPaxRecord(ms, "path", path);
        if (!string.IsNullOrEmpty(linkPath))
            AppendPaxRecord(ms, "linkpath", linkPath);
        return ms.ToArray();
    }

    private static void AppendPaxRecord(MemoryStream ms, string key, string value)
    {
        byte[] body = Encoding.UTF8.GetBytes(" " + key + "=" + value + "\n");
        int digits = 1;
        while (true)
        {
            int total = digits + body.Length;
            int actualDigits = total.ToString().Length;
            if (actualDigits == digits)
            {
                byte[] lenBytes = Encoding.ASCII.GetBytes(total.ToString());
                ms.Write(lenBytes, 0, lenBytes.Length);
                ms.Write(body, 0, body.Length);
                break;
            }
            digits = actualDigits;
        }
    }

    private static bool TrySplitUstarPath(string path, out string prefix, out string name)
    {
        prefix = string.Empty;
        name = path;
        for (int i = Math.Min(path.Length - 2, 155); i >= 1; i--)
        {
            if (path[i] == '/')
            {
                string p = path.Substring(0, i);
                string n = path.Substring(i + 1);
                if (p.Length <= 155 && n.Length >= 1 && n.Length <= 100)
                {
                    prefix = p;
                    name = n;
                    return true;
                }
            }
        }
        return false;
    }

    private static string ShortAsciiFallback(string path, int idx)
    {
        StringBuilder sb = new StringBuilder();
        for (int i = 0; i < path.Length && sb.Length < 80; i++)
        {
            char c = path[i];
            sb.Append(c <= 0x7E && c >= 0x20 ? c : '_');
        }
        string s = sb.ToString();
        return s.Length > 0 ? s : ("entry_" + idx);
    }

    private static bool IsPureAscii(string s)
    {
        if (string.IsNullOrEmpty(s)) return true;
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] > 0x7F) return false;
        }
        return true;
    }
}
'@
}

$RepoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $RepoRoot

function Get-ProjectAppVersion([string]$repoRoot) {
    $propsFile = Join-Path $repoRoot "Directory.Build.props"
    if (Test-Path -LiteralPath $propsFile) {
        try {
            [xml]$xml = Get-Content -LiteralPath $propsFile -Encoding UTF8
            $ver = $xml.Project.PropertyGroup.Version
            if (-not [string]::IsNullOrWhiteSpace($ver)) {
                return $ver.Trim()
            }
        } catch { }
    }
    return "0.1.0"
}

function Test-IsUnixExecutableFile([string]$fileName) {
    if ($fileName -in @("CrossSVN", "xsvn-gui", "xsvn-daemon", "xsubwcrev", "uninstall-crosssvn", "createdump")) {
        return $true
    }
    if ($fileName.EndsWith(".sh", [StringComparison]::OrdinalIgnoreCase) -or
        $fileName.EndsWith(".command", [StringComparison]::OrdinalIgnoreCase)) {
        return $true
    }
    return $false
}

function Add-DirectoryTreeToTarSpec(
    [string]$diskRootDir,
    [string]$archivePrefix,
    [System.Collections.Generic.List[string]]$entryPaths,
    [System.Collections.Generic.List[string]]$targets,
    [System.Collections.Generic.List[int]]$modes,
    [System.Collections.Generic.List[int]]$types
) {
    $normPrefix = $archivePrefix.Trim('/')
    if ($normPrefix -ne "") {
        $entryPaths.Add("$normPrefix/")
        $targets.Add("")
        $modes.Add(493) # 0755
        $types.Add(5)
    }

    $rootFull = (Resolve-Path -LiteralPath $diskRootDir).Path.TrimEnd('\', '/')
    $items = Get-ChildItem -LiteralPath $rootFull -Recurse -Force | Sort-Object FullName
    foreach ($it in $items) {
        $rel = $it.FullName.Substring($rootFull.Length).TrimStart('\', '/').Replace('\', '/')
        if ([string]::IsNullOrEmpty($rel)) { continue }
        # Skip macOS AppleDouble Finder metadata files if any
        $leaf = $it.Name
        if ($leaf.StartsWith("._") -or $leaf -eq ".DS_Store") { continue }

        $arcPath = if ($normPrefix -ne "") { "$normPrefix/$rel" } else { $rel }
        if ($it.PSIsContainer) {
            $entryPaths.Add("$arcPath/")
            $targets.Add("")
            $modes.Add(493) # 0755
            $types.Add(5)
        } else {
            $entryPaths.Add($arcPath)
            $targets.Add($it.FullName)
            $mode = if (Test-IsUnixExecutableFile $leaf) { 493 } else { 420 } # 0755 vs 0644
            $modes.Add($mode)
            $types.Add(0)
        }
    }
}

function New-PosixTarGzFromItems(
    [string]$outTarGzPath,
    [string]$baseDir,
    [string[]]$childNames,
    [string]$outerPrefix = ""
) {
    $ep = New-Object System.Collections.Generic.List[string]
    $tg = New-Object System.Collections.Generic.List[string]
    $md = New-Object System.Collections.Generic.List[int]
    $tp = New-Object System.Collections.Generic.List[int]

    $normOuter = $outerPrefix.Trim('/')
    if ($normOuter -ne "") {
        $ep.Add("$normOuter/")
        $tg.Add("")
        $md.Add(493)
        $tp.Add(5)
    }

    foreach ($name in $childNames) {
        $full = Join-Path $baseDir $name
        $arcName = if ($normOuter -ne "") { "$normOuter/$name" } else { $name }
        if (Test-Path -LiteralPath $full -PathType Container) {
            Add-DirectoryTreeToTarSpec -diskRootDir $full -archivePrefix $arcName -entryPaths $ep -targets $tg -modes $md -types $tp
        } elseif (Test-Path -LiteralPath $full -PathType Leaf) {
            $ep.Add($arcName)
            $tg.Add((Resolve-Path -LiteralPath $full).Path)
            $md.Add($(if (Test-IsUnixExecutableFile $name) { 493 } else { 420 }))
            $tp.Add(0)
        }
    }

    [CrossSvnLinuxPackager]::CreatePosixTarGz($outTarGzPath, $ep.ToArray(), $tg.ToArray(), $md.ToArray(), $tp.ToArray())
}

function New-LinuxRunInstaller(
    [string]$appVersion,
    [string]$payloadTarGzPath,
    [string]$runOutPath
) {
    $stubScript = @'
#!/usr/bin/env bash
set -e

APP_VERSION="__APP_VER__"
PAYLOAD_OFFSET=$((10#0000000000))

SILENT=0
FORCE_CLI=0
UNINSTALL=0
CUSTOM_DIR=""
NO_DESKTOP=0
NO_APP_MENU=0
NO_FILE_MENU=0
NO_PATH=0

for arg in "$@"; do
    case "$arg" in
        --silent|-q|/S) SILENT=1 ;;
        --cli) FORCE_CLI=1 ;;
        --uninstall|/U) UNINSTALL=1 ;;
        --dir=*) CUSTOM_DIR="${arg#*=}" ;;
        --no-desktop) NO_DESKTOP=1 ;;
        --no-startmenu|--no-appmenu) NO_APP_MENU=1 ;;
        --no-menu) NO_FILE_MENU=1 ;;
        --no-path) NO_PATH=1 ;;
        --help|-h)
            echo "CrossSVN v$APP_VERSION Linux Installer"
            echo "Usage: $0 [--silent|-q] [--cli] [--dir=/path/to/CrossSVN] [--uninstall] [--no-desktop] [--no-menu] [--no-path]"
            exit 0
            ;;
    esac
done

if [ "$UNINSTALL" -eq 1 ]; then
    DEFAULT_DIR="$HOME/.local/share/CrossSVN"
    [ "$(id -u)" -eq 0 ] && DEFAULT_DIR="/opt/CrossSVN"
    TARGET_DIR="${CUSTOM_DIR:-$DEFAULT_DIR}"
    if [ -x "$TARGET_DIR/uninstall-crosssvn" ]; then
        if [ "$SILENT" -eq 1 ]; then
            exec "$TARGET_DIR/uninstall-crosssvn" --silent
        else
            exec "$TARGET_DIR/uninstall-crosssvn"
        fi
    fi
    echo "未在 $TARGET_DIR 找到已安装的 CrossSVN。"
    exit 1
fi

STAGE_DIR="$(mktemp -d "${TMPDIR:-/tmp}/crosssvn_setup.XXXXXX")"
cleanup() { rm -rf "$STAGE_DIR" >/dev/null 2>&1 || true; }
trap cleanup EXIT

echo "==> 正在校验并解压 CrossSVN v$APP_VERSION 安装载荷..."
LC_ALL=C tail -c +$((PAYLOAD_OFFSET + 1)) "$0" | tar -xzf - -C "$STAGE_DIR"
PAYLOAD_DIR="$STAGE_DIR/linux-x64"
[ ! -d "$PAYLOAD_DIR" ] && PAYLOAD_DIR="$STAGE_DIR"
chmod +x "$PAYLOAD_DIR/CrossSVN" "$PAYLOAD_DIR/xsvn-daemon" "$PAYLOAD_DIR/xsubwcrev" 2>/dev/null || true

# Launch graphical Avalonia Setup Wizard when desktop display is available and not in silent/CLI mode
if [ "$SILENT" -eq 0 ] && [ "$FORCE_CLI" -eq 0 ] && { [ -n "${DISPLAY:-}" ] || [ -n "${WAYLAND_DISPLAY:-}" ]; }; then
    echo "==> 正在启动图形化安装向导 (若无桌面环境可附加 --cli 或 --silent 参数)..."
    if "$PAYLOAD_DIR/CrossSVN" --command setup-wizard --path "$PAYLOAD_DIR"; then
        exit 0
    fi
    echo "提示: 图形界面未能打开，自动回退至命令行安装模式..."
fi

DEFAULT_DIR="$HOME/.local/share/CrossSVN"
[ "$(id -u)" -eq 0 ] && DEFAULT_DIR="/opt/CrossSVN"
TARGET_DIR="${CUSTOM_DIR:-$DEFAULT_DIR}"

echo "==> [1/5] 正在安装程序文件至: $TARGET_DIR ..."
pkill -f "$TARGET_DIR/xsvn-daemon" >/dev/null 2>&1 || true
pkill -f "$TARGET_DIR/CrossSVN" >/dev/null 2>&1 || true
pkill -f "$TARGET_DIR/xsvn-gui" >/dev/null 2>&1 || true
mkdir -p "$TARGET_DIR"
rm -f "$TARGET_DIR/xsvn-gui" 2>/dev/null || true
cp -Rf "$PAYLOAD_DIR"/. "$TARGET_DIR"/
chmod +x "$TARGET_DIR/CrossSVN" "$TARGET_DIR/xsvn-daemon" "$TARGET_DIR/xsubwcrev"

cat > "$TARGET_DIR/uninstall-crosssvn" <<UNINS_EOF
#!/usr/bin/env bash
set -e
INSTALL_DIR="$TARGET_DIR"
if [ "\${1:-}" != "--silent" ] && [ "\${1:-}" != "-q" ] && [ -x "\$INSTALL_DIR/CrossSVN" ]; then
    if [ -n "\${DISPLAY:-}" ] || [ -n "\${WAYLAND_DISPLAY:-}" ]; then
        exec "\$INSTALL_DIR/CrossSVN" --command uninstall-wizard --path "\$INSTALL_DIR"
    fi
fi
echo "==> 正在卸载 CrossSVN (\$INSTALL_DIR)..."
[ -x "\$INSTALL_DIR/xsvn-daemon" ] && "\$INSTALL_DIR/xsvn-daemon" --uninstall-menu >/dev/null 2>&1 || true
[ -x "\$INSTALL_DIR/xsvn-daemon" ] && "\$INSTALL_DIR/xsvn-daemon" --uninstall-overlays "\$INSTALL_DIR" >/dev/null 2>&1 || true
pkill -f "\$INSTALL_DIR/xsvn-daemon" >/dev/null 2>&1 || true
rm -f "\$HOME/.local/bin/CrossSVN" "\$HOME/.local/bin/crosssvn" "\$HOME/.local/bin/xsvn-gui" "\$HOME/.local/bin/xsvn-daemon" "\$HOME/.local/bin/xsubwcrev" "\$HOME/.local/bin/crosssvn-uninstall"
rm -f "\$HOME/.local/share/applications/crosssvn.desktop" "\$HOME/Desktop/CrossSVN.desktop" "\$HOME/桌面/CrossSVN.desktop"
rm -f "\$HOME/.crosssvn/ipc.sock" "\$HOME/.crosssvn/ipc.port" 2>/dev/null || true
if [ "\${1:-}" = "--purge" ] || [ "\${2:-}" = "--purge" ]; then
    rm -rf "\$HOME/.crosssvn" 2>/dev/null || true
fi
( sleep 1; rm -rf "\$INSTALL_DIR" ) >/dev/null 2>&1 &
echo "✓ CrossSVN 卸载完成！"
UNINS_EOF
chmod +x "$TARGET_DIR/uninstall-crosssvn"

DESKTOP_CONTENT="[Desktop Entry]
Version=1.0
Name=CrossSVN
Comment=Cross-Platform Graphical SVN Client
Exec=\"$TARGET_DIR/CrossSVN\" %U
Icon=$TARGET_DIR/app.png
Terminal=false
Type=Application
Categories=Development;RevisionControl;
MimeType=x-scheme-handler/tsvncmd;x-scheme-handler/xsvncmd;
StartupWMClass=CrossSVN
Actions=Uninstall;

[Desktop Action Uninstall]
Name=Uninstall CrossSVN
Name[zh_CN]=卸载 CrossSVN
Name[zh_TW]=解除安裝 CrossSVN
Exec=\"$TARGET_DIR/CrossSVN\" --command uninstall-wizard --path \"$TARGET_DIR\"
Icon=user-trash"

if [ "$NO_APP_MENU" -eq 0 ]; then
    echo "==> [2/5] 正在注册系统应用程序菜单快捷方式..."
    mkdir -p "$HOME/.local/share/applications"
    printf '%s\n' "$DESKTOP_CONTENT" > "$HOME/.local/share/applications/crosssvn.desktop"
    chmod +x "$HOME/.local/share/applications/crosssvn.desktop"
    command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database "$HOME/.local/share/applications" >/dev/null 2>&1 || true
fi

if [ "$NO_DESKTOP" -eq 0 ]; then
    DESK_DIR="$HOME/Desktop"
    [ ! -d "$DESK_DIR" ] && [ -d "$HOME/桌面" ] && DESK_DIR="$HOME/桌面"
    if [ -d "$DESK_DIR" ]; then
        echo "==> [3/5] 正在创建桌面快捷方式..."
        printf '%s\n' "$DESKTOP_CONTENT" > "$DESK_DIR/CrossSVN.desktop"
        chmod +x "$DESK_DIR/CrossSVN.desktop"
        command -v gio >/dev/null 2>&1 && gio set "$DESK_DIR/CrossSVN.desktop" metadata::trusted true >/dev/null 2>&1 || true
    fi
fi

if [ "$NO_FILE_MENU" -eq 0 ]; then
    echo "==> [4/5] 正在集成 Nautilus / Cinnamon Nemo / KDE Dolphin 右键菜单与状态角标扩展..."
    if [ "$(id -u)" -eq 0 ] && [ -n "${SUDO_USER:-}" ] && [ "$SUDO_USER" != "root" ]; then
        if command -v runuser >/dev/null 2>&1; then
            if command -v timeout >/dev/null 2>&1; then
                timeout 15 runuser -u "$SUDO_USER" -- "$TARGET_DIR/xsvn-daemon" --install-menu "$TARGET_DIR/CrossSVN" --no-daemon </dev/null >/dev/null 2>&1 || true
            else
                runuser -u "$SUDO_USER" -- "$TARGET_DIR/xsvn-daemon" --install-menu "$TARGET_DIR/CrossSVN" --no-daemon </dev/null >/dev/null 2>&1 || true
            fi
        else
            su -s /bin/sh "$SUDO_USER" -c "\"$TARGET_DIR/xsvn-daemon\" --install-menu \"$TARGET_DIR/CrossSVN\" --no-daemon" </dev/null >/dev/null 2>&1 || true
        fi
    else
        if command -v timeout >/dev/null 2>&1; then
            timeout 15 "$TARGET_DIR/xsvn-daemon" --install-menu "$TARGET_DIR/CrossSVN" </dev/null >/dev/null 2>&1 || true
        else
            "$TARGET_DIR/xsvn-daemon" --install-menu "$TARGET_DIR/CrossSVN" </dev/null >/dev/null 2>&1 || true
        fi
    fi
else
    if command -v setsid >/dev/null 2>&1; then
        setsid "$TARGET_DIR/xsvn-daemon" --background </dev/null >/dev/null 2>&1 &
    else
        nohup "$TARGET_DIR/xsvn-daemon" --background </dev/null >/dev/null 2>&1 &
    fi
fi

if [ "$NO_PATH" -eq 0 ]; then
    echo "==> [5/5] 正在配置 ~/.local/bin 命令行工具软链..."
    mkdir -p "$HOME/.local/bin"
    rm -f "$HOME/.local/bin/xsvn-gui"
    ln -sf "$TARGET_DIR/CrossSVN" "$HOME/.local/bin/CrossSVN"
    ln -sf "$TARGET_DIR/CrossSVN" "$HOME/.local/bin/crosssvn"
    ln -sf "$TARGET_DIR/xsvn-daemon" "$HOME/.local/bin/xsvn-daemon"
    ln -sf "$TARGET_DIR/xsubwcrev" "$HOME/.local/bin/xsubwcrev"
    ln -sf "$TARGET_DIR/uninstall-crosssvn" "$HOME/.local/bin/crosssvn-uninstall"
    for rc in "$HOME/.profile" "$HOME/.bashrc"; do
        if [ -f "$rc" ] && ! grep -q '\.local/bin' "$rc" 2>/dev/null; then
            printf '\n# Added by CrossSVN Setup\nexport PATH="$HOME/.local/bin:$PATH"\n' >> "$rc"
        fi
    done
fi

if ! command -v svn >/dev/null 2>&1; then
    echo "提示: 未检测到系统 svn 命令，建议执行: sudo apt update && sudo apt install -y subversion (或 dnf/pacman)"
fi
if command -v nautilus >/dev/null 2>&1 && ! ls /usr/lib/*/nautilus/extensions-*/libnautilus-python.so /usr/lib*/nautilus/extensions-*/libnautilus-python.so >/dev/null 2>&1; then
    echo "提示: 如需在 GNOME Files (Nautilus) 显示实时 SVN 状态角标，请执行: sudo apt update && sudo apt install -y python3-nautilus && nautilus -q"
fi
echo "✓ CrossSVN v$APP_VERSION 安装完成！运行 CrossSVN 启动，或运行 crosssvn-uninstall 卸载。"
exit 0
__CROSSSVN_PAYLOAD_BELOW__
'@
    $stubScript = $stubScript.Replace("__APP_VER__", $appVersion)
    if (Test-Path -LiteralPath $runOutPath) { Remove-Item -Force -LiteralPath $runOutPath }
    [CrossSvnLinuxPackager]::CreateSelfExtractingRun($runOutPath, $stubScript, $payloadTarGzPath)
    if (-not $IsWinHost) { & chmod +x $runOutPath }
}

function New-LinuxDebInstaller(
    [string]$appVersion,
    [string]$stageDir,
    [string]$appPngPath,
    [string]$debOutPath
) {
    $tempDeb = Join-Path ([System.IO.Path]::GetTempPath()) ("xsvn_deb_" + [guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Force -Path $tempDeb | Out-Null

    try {
        $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
        $totalBytes = (Get-ChildItem -LiteralPath $stageDir -Recurse -File | Measure-Object -Property Length -Sum).Sum
        $installedKb = [int][Math]::Max(1024, [Math]::Ceiling($totalBytes / 1024.0))

        # 1. Build control.tar.gz (./control, ./postinst, ./prerm)
        $controlFile = Join-Path $tempDeb "control"
        $postinstFile = Join-Path $tempDeb "postinst"
        $prermFile = Join-Path $tempDeb "prerm"

        $controlText = @"
Package: crosssvn
Version: $appVersion
Section: vcs
Priority: optional
Architecture: amd64
Installed-Size: $installedKb
Recommends: subversion, python3-nautilus
Suggests: nemo-python
Maintainer: CrossSVN <noreply@crosssvn.io>
Homepage: https://github.com/arrxi/CrossSVN
Description: Cross-Platform Graphical SVN Client (TortoiseSVN alternative)
 Self-contained graphical Subversion client built with .NET 8 and Avalonia UI,
 featuring built-in 3-way merge, image/spreadsheet diff, and file manager menus.
"@ -replace "`r`n", "`n"
        if (-not $controlText.EndsWith("`n")) { $controlText += "`n" }
        [System.IO.File]::WriteAllText($controlFile, $controlText, $utf8NoBom)

        $postinstText = @'
#!/bin/sh
set -e
rm -f /usr/bin/xsvn-gui /opt/crosssvn/xsvn-gui 2>/dev/null || true
chmod 755 /opt/crosssvn/CrossSVN /opt/crosssvn/xsvn-daemon /opt/crosssvn/xsubwcrev /opt/crosssvn/uninstall-crosssvn 2>/dev/null || true
ln -sf /opt/crosssvn/CrossSVN /usr/bin/CrossSVN
ln -sf /opt/crosssvn/CrossSVN /usr/bin/crosssvn
ln -sf /opt/crosssvn/xsvn-daemon /usr/bin/xsvn-daemon
ln -sf /opt/crosssvn/xsubwcrev /usr/bin/xsubwcrev
ln -sf /opt/crosssvn/uninstall-crosssvn /usr/bin/crosssvn-uninstall
if command -v update-desktop-database >/dev/null 2>&1; then
    update-desktop-database /usr/share/applications >/dev/null 2>&1 || true
fi
if [ -n "${SUDO_USER:-}" ] && [ "$SUDO_USER" != "root" ]; then
    # Use non-login user switch + --no-daemon + /dev/null stdio + timeout so dpkg/apt never hangs
    # on PAM login shells, PTYs, or inherited debconf/pipe FDs. Background daemon auto-starts via
    # /etc/xdg/autostart/crosssvn-daemon.desktop, CrossSVN, and crosssvn_nautilus.py on demand.
    if command -v runuser >/dev/null 2>&1; then
        if command -v timeout >/dev/null 2>&1; then
            timeout 15 runuser -u "$SUDO_USER" -- /opt/crosssvn/xsvn-daemon --install-menu /opt/crosssvn/CrossSVN --no-daemon </dev/null >/dev/null 2>&1 || true
        else
            runuser -u "$SUDO_USER" -- /opt/crosssvn/xsvn-daemon --install-menu /opt/crosssvn/CrossSVN --no-daemon </dev/null >/dev/null 2>&1 || true
        fi
    else
        if command -v timeout >/dev/null 2>&1; then
            timeout 15 su -s /bin/sh "$SUDO_USER" -c '"/opt/crosssvn/xsvn-daemon" --install-menu "/opt/crosssvn/CrossSVN" --no-daemon' </dev/null >/dev/null 2>&1 || true
        else
            su -s /bin/sh "$SUDO_USER" -c '"/opt/crosssvn/xsvn-daemon" --install-menu "/opt/crosssvn/CrossSVN" --no-daemon' </dev/null >/dev/null 2>&1 || true
        fi
    fi
fi
exit 0
'@ -replace "`r`n", "`n"
        [System.IO.File]::WriteAllText($postinstFile, $postinstText, $utf8NoBom)

        $prermText = @'
#!/bin/sh
set -e
rm -f /usr/bin/CrossSVN /usr/bin/crosssvn /usr/bin/xsvn-gui /usr/bin/xsvn-daemon /usr/bin/xsubwcrev /usr/bin/crosssvn-uninstall
rm -rf /usr/share/nautilus-python/extensions/__pycache__/crosssvn_nautilus* \
       /usr/share/nemo-python/extensions/__pycache__/crosssvn_nemo* 2>/dev/null || true
rmdir /usr/share/nautilus-python/extensions/__pycache__ \
      /usr/share/nemo-python/extensions/__pycache__ 2>/dev/null || true

if [ "${1:-remove}" = "remove" ] || [ "${1:-}" = "deconfigure" ]; then
    pkill -f "/opt/crosssvn/xsvn-daemon" >/dev/null 2>&1 || true

    if [ -n "${SUDO_USER:-}" ] && [ "$SUDO_USER" != "root" ] && [ -x "/opt/crosssvn/xsvn-daemon" ]; then
        if command -v runuser >/dev/null 2>&1; then
            runuser -u "$SUDO_USER" -- /opt/crosssvn/xsvn-daemon --uninstall-menu </dev/null >/dev/null 2>&1 || true
        else
            su -s /bin/sh "$SUDO_USER" -c '"/opt/crosssvn/xsvn-daemon" --uninstall-menu' </dev/null >/dev/null 2>&1 || true
        fi
    fi

    # Also clean user-space menu/autostart artifacts across /home/* when uninstalled from Ubuntu App Center (where SUDO_USER is empty)
    for uhome in /home/*; do
        [ -d "$uhome" ] || continue
        uname_owner="$(stat -c '%U' "$uhome" 2>/dev/null || true)"
        if [ -n "$uname_owner" ] && [ "$uname_owner" != "root" ] && [ "$uname_owner" != "${SUDO_USER:-}" ] && [ -x "/opt/crosssvn/xsvn-daemon" ] && command -v runuser >/dev/null 2>&1; then
            runuser -u "$uname_owner" -- /opt/crosssvn/xsvn-daemon --uninstall-menu </dev/null >/dev/null 2>&1 || true
        fi
        rm -rf "$uhome/.local/share/nautilus/scripts/CrossSVN" \
               "$uhome/.local/share/nautilus-python/extensions/crosssvn_nautilus.py" \
               "$uhome/.local/share/nemo/actions"/crosssvn_*.nemo_action \
               "$uhome/.local/share/nemo/actions/crosssvn_invoke.sh" \
               "$uhome/.local/share/nemo-python/extensions/crosssvn_nemo.py" \
               "$uhome/.local/share/kio/servicemenus/crosssvn_dolphin.desktop" \
               "$uhome/.config/autostart/crosssvn-daemon.desktop" \
               "$uhome/.crosssvn/ipc.sock" "$uhome/.crosssvn/ipc.port" 2>/dev/null || true
    done
fi
exit 0
'@ -replace "`r`n", "`n"
        [System.IO.File]::WriteAllText($prermFile, $prermText, $utf8NoBom)

        $controlTarGz = Join-Path $tempDeb "control.tar.gz"
        [CrossSvnLinuxPackager]::CreatePosixTarGz(
            $controlTarGz,
            @("./", "./control", "./postinst", "./prerm"),
            @("", $controlFile, $postinstFile, $prermFile),
            @(493, 420, 493, 493), # 0755, 0644, 0755, 0755
            @(5, 0, 0, 0)
        )

        # 2. Build data.tar.gz (/opt/crosssvn/*, /usr/share/applications/crosssvn.desktop, /usr/share/pixmaps/crosssvn.png)
        $desktopFile = Join-Path $tempDeb "crosssvn.desktop"
        $desktopText = @'
[Desktop Entry]
Version=1.0
Name=CrossSVN
Comment=Cross-Platform Graphical SVN Client
Exec=/opt/crosssvn/CrossSVN %U
Icon=crosssvn
Terminal=false
Type=Application
Categories=Development;RevisionControl;
MimeType=x-scheme-handler/tsvncmd;x-scheme-handler/xsvncmd;
StartupWMClass=CrossSVN
Actions=Uninstall;

[Desktop Action Uninstall]
Name=Uninstall CrossSVN
Name[zh_CN]=卸载 CrossSVN
Name[zh_TW]=解除安裝 CrossSVN
Exec=/opt/crosssvn/CrossSVN --command uninstall-wizard --path /opt/crosssvn
Icon=user-trash
'@ -replace "`r`n", "`n"
        [System.IO.File]::WriteAllText($desktopFile, $desktopText, $utf8NoBom)

        $debUninsFile = Join-Path $tempDeb "uninstall-crosssvn"
        $debUninsText = @'
#!/usr/bin/env bash
set -e
if [ "${1:-}" != "--silent" ] && [ "${1:-}" != "-q" ] && [ -x "/opt/crosssvn/CrossSVN" ]; then
    if [ -n "${DISPLAY:-}" ] || [ -n "${WAYLAND_DISPLAY:-}" ]; then
        exec /opt/crosssvn/CrossSVN --command uninstall-wizard --path /opt/crosssvn
    fi
fi
echo "==> 正在卸载 CrossSVN (.deb 系统包)..."
if [ "$(id -u)" -eq 0 ]; then
    DEBIAN_FRONTEND=noninteractive apt-get purge -y crosssvn || dpkg --purge crosssvn
else
    sudo apt-get purge -y crosssvn || sudo dpkg --purge crosssvn
fi
if [ "${1:-}" = "--purge" ] || [ "${2:-}" = "--purge" ]; then
    rm -rf "$HOME/.crosssvn" 2>/dev/null || true
fi
echo "✓ CrossSVN 卸载完成！"
'@ -replace "`r`n", "`n"
        [System.IO.File]::WriteAllText($debUninsFile, $debUninsText, $utf8NoBom)

        $ep = New-Object System.Collections.Generic.List[string]
        $tg = New-Object System.Collections.Generic.List[string]
        $md = New-Object System.Collections.Generic.List[int]
        $tp = New-Object System.Collections.Generic.List[int]

        foreach ($dirEntry in @("./", "./etc/", "./etc/xdg/", "./etc/xdg/autostart/", "./opt/", "./usr/", "./usr/bin/", "./usr/share/", "./usr/share/applications/", "./usr/share/pixmaps/", "./usr/share/nautilus-python/", "./usr/share/nautilus-python/extensions/", "./usr/share/nemo-python/", "./usr/share/nemo-python/extensions/")) {
            $ep.Add($dirEntry); $tg.Add(""); $md.Add(493); $tp.Add(5)
        }

        Add-DirectoryTreeToTarSpec -diskRootDir $stageDir -archivePrefix "./opt/crosssvn" -entryPaths $ep -targets $tg -modes $md -types $tp

        $autostartFile = Join-Path $tempDeb "crosssvn-daemon.desktop"
        $autostartText = @'
[Desktop Entry]
Type=Application
Name=CrossSVN Cache Daemon
Comment=Background SVN Working Copy Status Badge Daemon
Exec=/opt/crosssvn/xsvn-daemon --background
Terminal=false
Hidden=false
X-GNOME-Autostart-enabled=true
'@ -replace "`r`n", "`n"
        [System.IO.File]::WriteAllText($autostartFile, $autostartText, $utf8NoBom)

        $ep.Add("./etc/xdg/autostart/crosssvn-daemon.desktop"); $tg.Add($autostartFile); $md.Add(420); $tp.Add(0)
        $ep.Add("./usr/share/applications/crosssvn.desktop"); $tg.Add($desktopFile); $md.Add(420); $tp.Add(0)
        $ep.Add("./usr/share/pixmaps/crosssvn.png"); $tg.Add((Resolve-Path -LiteralPath $appPngPath).Path); $md.Add(420); $tp.Add(0)
        $nautPy = Join-Path $stageDir "crosssvn_nautilus.py"
        if (Test-Path -LiteralPath $nautPy) {
            $ep.Add("./usr/share/nautilus-python/extensions/crosssvn_nautilus.py"); $tg.Add((Resolve-Path -LiteralPath $nautPy).Path); $md.Add(420); $tp.Add(0)
        }
        $nemoPy = Join-Path $stageDir "crosssvn_nemo.py"
        if (Test-Path -LiteralPath $nemoPy) {
            $ep.Add("./usr/share/nemo-python/extensions/crosssvn_nemo.py"); $tg.Add((Resolve-Path -LiteralPath $nemoPy).Path); $md.Add(420); $tp.Add(0)
        }

        # Include uninstall-crosssvn and /usr/bin symlinks directly in data.tar.gz so dpkg tracks them cleanly
        $ep.Add("./opt/crosssvn/uninstall-crosssvn"); $tg.Add($debUninsFile); $md.Add(493); $tp.Add(0)
        $ep.Add("./usr/bin/CrossSVN"); $tg.Add("/opt/crosssvn/CrossSVN"); $md.Add(511); $tp.Add(2)
        $ep.Add("./usr/bin/crosssvn"); $tg.Add("/opt/crosssvn/CrossSVN"); $md.Add(511); $tp.Add(2)
        $ep.Add("./usr/bin/xsvn-daemon"); $tg.Add("/opt/crosssvn/xsvn-daemon"); $md.Add(511); $tp.Add(2)
        $ep.Add("./usr/bin/xsubwcrev"); $tg.Add("/opt/crosssvn/xsubwcrev"); $md.Add(511); $tp.Add(2)
        $ep.Add("./usr/bin/crosssvn-uninstall"); $tg.Add("/opt/crosssvn/uninstall-crosssvn"); $md.Add(511); $tp.Add(2)

        $dataTarGz = Join-Path $tempDeb "data.tar.gz"
        [CrossSvnLinuxPackager]::CreatePosixTarGz($dataTarGz, $ep.ToArray(), $tg.ToArray(), $md.ToArray(), $tp.ToArray())

        if (Test-Path -LiteralPath $debOutPath) { Remove-Item -Force -LiteralPath $debOutPath }
        [CrossSvnLinuxPackager]::CreateDebPackage($debOutPath, $controlTarGz, $dataTarGz)
    } finally {
        if (Test-Path -LiteralPath $tempDeb) {
            Remove-Item -Recurse -Force -LiteralPath $tempDeb -ErrorAction SilentlyContinue
        }
    }
}

try {
    $DistFull = if ([System.IO.Path]::IsPathRooted($OutputRoot)) {
        [System.IO.Path]::GetFullPath($OutputRoot)
    } else {
        Join-Path $RepoRoot $OutputRoot
    }
    New-Item -ItemType Directory -Force -Path $DistFull | Out-Null

    $AppVersion = Get-ProjectAppVersion -repoRoot $RepoRoot
    $AppPng = Join-Path $RepoRoot "src/CrossSvn.Gui/Assets/Icons/app.png"

    Write-Host "==> [0] 使用 .NET SDK: $DotnetSdkVerText ($DotnetBin)" -ForegroundColor Cyan

    $ResolvedTargets = $Targets | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne "" }

    foreach ($rid in $ResolvedTargets) {
        if (-not $rid.StartsWith("linux-")) {
            throw "publish-linux.ps1 仅支持 Linux 目标 (linux-*)，收到不支持的目标: $rid"
        }

        Write-Host "`n==> [构建 $rid] 正在交叉编译自包含发行包..." -ForegroundColor Green
        $finalStageDir = Join-Path $DistFull $rid
        $stageDir = $finalStageDir

        if (Test-Path -LiteralPath $finalStageDir) {
            try {
                Remove-Item -Recurse -Force -LiteralPath $finalStageDir -ErrorAction Stop
            } catch {
                Write-Host "    提示: $finalStageDir 中有正在运行的进程占用部分文件，自动启用独立临时目录完成构建打包..." -ForegroundColor Yellow
                $stageDir = Join-Path ([System.IO.Path]::GetTempPath()) ("xsvn_stage_" + $rid + "_" + [guid]::NewGuid().ToString("N").Substring(0, 8))
            }
        }
        New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

        & $DotnetBin publish "src/CrossSvn.Gui/CrossSvn.Gui.csproj" -c $Configuration -r $rid --self-contained true -p:DebugType=None -p:DebugSymbols=false -o $stageDir
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish Gui failed for $rid" }
        & $DotnetBin publish "src/CrossSvn.Daemon/CrossSvn.Daemon.csproj" -c $Configuration -r $rid --self-contained true -p:DebugType=None -p:DebugSymbols=false -o $stageDir
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish Daemon failed for $rid" }
        & $DotnetBin publish "src/CrossSvn.SubWcRev/CrossSvn.SubWcRev.csproj" -c $Configuration -r $rid --self-contained true -p:DebugType=None -p:DebugSymbols=false -o $stageDir
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish SubWcRev failed for $rid" }
        Copy-Item -Force $AppPng (Join-Path $stageDir "app.png")
        $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
        $nautilusPySrc = Join-Path $RepoRoot "native/linux/crosssvn_nautilus.py"
        if (Test-Path -LiteralPath $nautilusPySrc) {
            $pyText = ([System.IO.File]::ReadAllText($nautilusPySrc, [System.Text.Encoding]::UTF8)) -replace "`r`n", "`n"
            [System.IO.File]::WriteAllText((Join-Path $stageDir "crosssvn_nautilus.py"), $pyText, $utf8NoBom)
        }
        $nemoPySrc = Join-Path $RepoRoot "native/linux/crosssvn_nemo.py"
        if (Test-Path -LiteralPath $nemoPySrc) {
            $pyText = ([System.IO.File]::ReadAllText($nemoPySrc, [System.Text.Encoding]::UTF8)) -replace "`r`n", "`n"
            [System.IO.File]::WriteAllText((Join-Path $stageDir "crosssvn_nemo.py"), $pyText, $utf8NoBom)
        }
        $linuxInstallSh = @'
#!/usr/bin/env bash
set -e
APP_DIR="$(cd "$(dirname "$0")" && pwd)"
chmod +x "$APP_DIR/CrossSVN" "$APP_DIR/xsvn-daemon" "$APP_DIR/xsubwcrev"

mkdir -p "$HOME/.local/share/applications"
cat > "$HOME/.local/share/applications/crosssvn.desktop" <<EOF
[Desktop Entry]
Name=CrossSVN
Comment=Cross-Platform Graphical SVN Client
Exec="$APP_DIR/CrossSVN" %U
Icon=$APP_DIR/app.png
Terminal=false
Type=Application
Categories=Development;RevisionControl;
StartupWMClass=CrossSVN
Actions=Uninstall;

[Desktop Action Uninstall]
Name=Uninstall CrossSVN
Name[zh_CN]=卸载 CrossSVN
Name[zh_TW]=解除安裝 CrossSVN
Exec="$APP_DIR/CrossSVN" --command uninstall-wizard --path "$APP_DIR"
Icon=user-trash
EOF

if command -v timeout >/dev/null 2>&1; then
    timeout 15 "$APP_DIR/xsvn-daemon" --install-menu "$APP_DIR/CrossSVN" </dev/null || true
else
    "$APP_DIR/xsvn-daemon" --install-menu "$APP_DIR/CrossSVN" </dev/null || true
fi

echo "CrossSVN Linux 桌面快捷方式与文件管理器右键菜单已安装完成！"
'@ -replace "`r`n", "`n"
        $linuxInstallPath = Join-Path $stageDir "install-linux.sh"
        [System.IO.File]::WriteAllText($linuxInstallPath, $linuxInstallSh, $utf8NoBom)
        if (-not $IsWinHost) { & chmod +x $linuxInstallPath }

        $archivePath = Join-Path $DistFull "CrossSVN-$rid.tar.gz"
        if (Test-Path $archivePath) { Remove-Item -Force $archivePath }
        New-PosixTarGzFromItems -outTarGzPath $archivePath -baseDir $DistFull -childNames @($rid)
        Write-Host "    已打包便携压缩包: $archivePath" -ForegroundColor Yellow

        if (-not $SkipInstaller) {
            $runPath = Join-Path $DistFull "CrossSVN-Setup-$rid.run"
            Write-Host "    正在封装 Linux 单文件自解压图形安装程序: $runPath ..." -ForegroundColor Cyan
            New-LinuxRunInstaller -appVersion $AppVersion -payloadTarGzPath $archivePath -runOutPath $runPath
            Write-Host "    已生成安装程序: $runPath" -ForegroundColor Yellow

            if ($rid -eq "linux-x64") {
                $debPath = Join-Path $DistFull "CrossSVN-Setup-$rid.deb"
                Write-Host "    正在封装 Debian/Ubuntu 原生安装包: $debPath ..." -ForegroundColor Cyan
                New-LinuxDebInstaller -appVersion $AppVersion -stageDir $stageDir -appPngPath $AppPng -debOutPath $debPath
                Write-Host "    已生成安装程序: $debPath" -ForegroundColor Yellow
            }
        }
    }

    Write-Host "`n==> [完成] Linux 目标平台构建打包完成！输出目录: $DistFull" -ForegroundColor Cyan
}
finally {
    Pop-Location
}
