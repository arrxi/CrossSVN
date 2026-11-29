<#
.SYNOPSIS
    一键交叉编译并打包 CrossSVN 全平台独立发行包与原生安装程序（免安装 .NET 运行时，兼容 Windows / macOS / Linux）。
    支持目标：win-x64, osx-arm64 (Apple Silicon Mac), osx-x64 (Intel Mac), linux-x64。

    默认同时输出免安装便携归档与各平台原生安装程序（可通过 -SkipInstaller 仅打便携包）：
      • Windows (win-x64)   : CrossSVN-Setup-win-x64.exe (单文件图形向导安装包) + CrossSVN-win-x64.zip
      • macOS   (osx-arm64) : CrossSVN-Setup-osx-arm64.pkg (原生 Installer.app 向导安装包) + CrossSVN-osx-arm64.tar.gz
      • macOS   (osx-x64)   : CrossSVN-Setup-osx-x64.pkg (原生 Installer.app 向导安装包) + CrossSVN-osx-x64.tar.gz
      • Linux   (linux-x64) : CrossSVN-Setup-linux-x64.run (单文件自解压图形/CLI 安装包)
                            + CrossSVN-Setup-linux-x64.deb (Debian/Ubuntu/Deepin 原生包)
                            + CrossSVN-linux-x64.tar.gz

.EXAMPLE
    # Windows 上一键交叉编译并生成全部平台便携包 + 安装程序
    powershell -ExecutionPolicy Bypass -File .\scripts\publish-all.ps1

    # macOS / Linux 上通过 PowerShell 7 (pwsh) 打包
    pwsh -File ./scripts/publish-all.ps1 -Targets osx-arm64
#>
param(
    [string[]]$Targets = @("win-x64", "osx-arm64", "osx-x64", "linux-x64"),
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

# Cross-platform native binary archive & installer synthesizer (C# 5 compatible for both Windows PowerShell 5.1 and pwsh 7+)
if (-not ("CrossSvnUnixPackager" -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

public static class CrossSvnUnixPackager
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

    // Writes a POSIX.1 070707 (odc) gzipped cpio archive for macOS .pkg Scripts
    public static void CreateCpioOdcGz(
        string outCpioGzPath,
        string[] entryPaths,
        string[] diskFiles,
        int[] modes,
        int[] types) // 0 = file, 5 = dir
    {
        long mtime = GetUnixTimeSeconds();
        using (FileStream fs = new FileStream(outCpioGzPath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (GZipStream gz = new GZipStream(fs, CompressionLevel.Optimal))
        {
            byte[] copyBuf = new byte[65536];
            for (int i = 0; i < entryPaths.Length; i++)
            {
                int ino = i + 1;
                int fullMode = types[i] == 5 ? (0x4000 | (modes[i] & 0xFFF)) : (0x8000 | (modes[i] & 0xFFF));
                int nlink = types[i] == 5 ? 2 : 1;
                long fileSize = types[i] == 0 ? new FileInfo(diskFiles[i]).Length : 0;

                WriteCpioOdcHeader(gz, ino, fullMode, nlink, mtime, entryPaths[i], fileSize);
                if (types[i] == 0 && fileSize > 0)
                {
                    using (FileStream inFs = new FileStream(diskFiles[i], FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        long rem = fileSize;
                        while (rem > 0)
                        {
                            int n = inFs.Read(copyBuf, 0, (int)Math.Min(copyBuf.Length, rem));
                            if (n <= 0) throw new EndOfStreamException("Unexpected EOF in cpio file " + diskFiles[i]);
                            gz.Write(copyBuf, 0, n);
                            rem -= n;
                        }
                    }
                }
            }

            WriteCpioOdcHeader(gz, 0, 0, 1, 0, "TRAILER!!!", 0);
        }
    }

    // Writes a native macOS flat Product Archive (.pkg / XAR v1 with SHA-1 & RFC 1950 Zlib TOC)
    public static void CreateMacProductPkg(
        string outPkgPath,
        string distributionXml,
        string zhWelcomeHtml,
        string zhConclusionHtml,
        string enWelcomeHtml,
        string enConclusionHtml,
        string packageInfoXml,
        string scriptsCpioGzPath)
    {
        string isoNow = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
        List<byte[]> smallHeapChunks = new List<byte[]>();
        long currentHeapOffset = 20; // First 20 bytes of heap hold SHA-1 of compressed TOC

        XarItem distItem = PrepareZlibMemoryItem("Distribution", Encoding.UTF8.GetBytes(distributionXml), ref currentHeapOffset, smallHeapChunks);
        XarItem zhWelItem = PrepareZlibMemoryItem("welcome.html", Encoding.UTF8.GetBytes(zhWelcomeHtml), ref currentHeapOffset, smallHeapChunks);
        XarItem zhConItem = PrepareZlibMemoryItem("conclusion.html", Encoding.UTF8.GetBytes(zhConclusionHtml), ref currentHeapOffset, smallHeapChunks);
        XarItem enWelItem = PrepareZlibMemoryItem("welcome.html", Encoding.UTF8.GetBytes(enWelcomeHtml), ref currentHeapOffset, smallHeapChunks);
        XarItem enConItem = PrepareZlibMemoryItem("conclusion.html", Encoding.UTF8.GetBytes(enConclusionHtml), ref currentHeapOffset, smallHeapChunks);
        XarItem pkgInfoItem = PrepareZlibMemoryItem("PackageInfo", Encoding.UTF8.GetBytes(packageInfoXml), ref currentHeapOffset, smallHeapChunks);

        FileInfo scriptsInfo = new FileInfo(scriptsCpioGzPath);
        long scriptsLen = scriptsInfo.Length;
        long scriptsOffset = currentHeapOffset;
        currentHeapOffset += scriptsLen;
        string scriptsSha1 = ComputeFileSha1Hex(scriptsCpioGzPath);

        XarItem scriptsItem = new XarItem();
        scriptsItem.Name = "Scripts";
        scriptsItem.Offset = scriptsOffset;
        scriptsItem.CompressedLength = scriptsLen;
        scriptsItem.UncompressedSize = scriptsLen;
        scriptsItem.EncodingStyle = "application/octet-stream";
        scriptsItem.ArchivedSha1 = scriptsSha1;
        scriptsItem.ExtractedSha1 = scriptsSha1;

        StringBuilder toc = new StringBuilder();
        toc.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        toc.Append("<xar>\n");
        toc.Append("  <toc>\n");
        toc.AppendFormat("    <creation-time>{0}</creation-time>\n", isoNow);
        toc.Append("    <checksum style=\"sha1\">\n");
        toc.Append("      <offset>0</offset>\n");
        toc.Append("      <size>20</size>\n");
        toc.Append("    </checksum>\n");

        int id = 1;
        AppendXarFileXml(toc, ref id, distItem, isoNow, "    ");

        // Resources directory with zh_CN.lproj and en.lproj
        AppendXarDirOpenXml(toc, ref id, "Resources", isoNow, "    ");
        AppendXarDirOpenXml(toc, ref id, "zh_CN.lproj", isoNow, "      ");
        AppendXarFileXml(toc, ref id, zhWelItem, isoNow, "        ");
        AppendXarFileXml(toc, ref id, zhConItem, isoNow, "        ");
        toc.Append("      </file>\n");
        AppendXarDirOpenXml(toc, ref id, "en.lproj", isoNow, "      ");
        AppendXarFileXml(toc, ref id, enWelItem, isoNow, "        ");
        AppendXarFileXml(toc, ref id, enConItem, isoNow, "        ");
        toc.Append("      </file>\n");
        toc.Append("    </file>\n");

        // Component subpackage directory: CrossSVNComponent.pkg
        AppendXarDirOpenXml(toc, ref id, "CrossSVNComponent.pkg", isoNow, "    ");
        AppendXarFileXml(toc, ref id, pkgInfoItem, isoNow, "      ");
        AppendXarFileXml(toc, ref id, scriptsItem, isoNow, "      ");
        toc.Append("    </file>\n");

        toc.Append("  </toc>\n");
        toc.Append("</xar>\n");

        byte[] tocRaw = Encoding.UTF8.GetBytes(toc.ToString());
        byte[] tocZlib = CompressZlibRfc1950(tocRaw);
        byte[] tocCompressedSha1;
        using (SHA1 sha = SHA1.Create())
        {
            tocCompressedSha1 = sha.ComputeHash(tocZlib);
        }

        using (FileStream outFs = new FileStream(outPkgPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            // 28-byte Big-Endian XAR header
            byte[] hdr = new byte[28];
            hdr[0] = (byte)'x'; hdr[1] = (byte)'a'; hdr[2] = (byte)'r'; hdr[3] = (byte)'!';
            WriteUInt16BE(hdr, 4, 28);
            WriteUInt16BE(hdr, 6, 1);
            WriteInt64BE(hdr, 8, tocZlib.Length);
            WriteInt64BE(hdr, 16, tocRaw.Length);
            WriteUInt32BE(hdr, 24, 1); // XAR_CKSUM_SHA1

            outFs.Write(hdr, 0, 28);
            outFs.Write(tocZlib, 0, tocZlib.Length);
            outFs.Write(tocCompressedSha1, 0, 20);

            for (int i = 0; i < smallHeapChunks.Count; i++)
            {
                byte[] ch = smallHeapChunks[i];
                outFs.Write(ch, 0, ch.Length);
            }

            using (FileStream sFs = new FileStream(scriptsCpioGzPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                sFs.CopyTo(outFs);
            }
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

    private sealed class XarItem
    {
        public string Name;
        public long Offset;
        public long CompressedLength;
        public long UncompressedSize;
        public string EncodingStyle;
        public string ArchivedSha1;
        public string ExtractedSha1;
    }

    private static XarItem PrepareZlibMemoryItem(string name, byte[] rawBytes, ref long heapOffset, List<byte[]> chunks)
    {
        byte[] comp = CompressZlibRfc1950(rawBytes);
        XarItem item = new XarItem();
        item.Name = name;
        item.Offset = heapOffset;
        item.CompressedLength = comp.Length;
        item.UncompressedSize = rawBytes.Length;
        item.EncodingStyle = "application/x-gzip";
        item.ExtractedSha1 = ComputeBytesSha1Hex(rawBytes);
        item.ArchivedSha1 = ComputeBytesSha1Hex(comp);
        chunks.Add(comp);
        heapOffset += comp.Length;
        return item;
    }

    private static void AppendXarDirOpenXml(StringBuilder sb, ref int id, string name, string isoNow, string indent)
    {
        sb.AppendFormat("{0}<file id=\"{1}\">\n", indent, id++);
        sb.AppendFormat("{0}  <name>{1}</name>\n", indent, EscapeXml(name));
        sb.AppendFormat("{0}  <type>directory</type>\n", indent);
        sb.AppendFormat("{0}  <mode>0755</mode>\n", indent);
        sb.AppendFormat("{0}  <uid>0</uid>\n", indent);
        sb.AppendFormat("{0}  <gid>0</gid>\n", indent);
        sb.AppendFormat("{0}  <user>root</user>\n", indent);
        sb.AppendFormat("{0}  <group>wheel</group>\n", indent);
        sb.AppendFormat("{0}  <ctime>{1}</ctime>\n", indent, isoNow);
        sb.AppendFormat("{0}  <mtime>{1}</mtime>\n", indent, isoNow);
        sb.AppendFormat("{0}  <atime>{1}</atime>\n", indent, isoNow);
    }

    private static void AppendXarFileXml(StringBuilder sb, ref int id, XarItem item, string isoNow, string indent)
    {
        sb.AppendFormat("{0}<file id=\"{1}\">\n", indent, id++);
        sb.AppendFormat("{0}  <name>{1}</name>\n", indent, EscapeXml(item.Name));
        sb.AppendFormat("{0}  <type>file</type>\n", indent);
        sb.AppendFormat("{0}  <mode>0644</mode>\n", indent);
        sb.AppendFormat("{0}  <uid>0</uid>\n", indent);
        sb.AppendFormat("{0}  <gid>0</gid>\n", indent);
        sb.AppendFormat("{0}  <user>root</user>\n", indent);
        sb.AppendFormat("{0}  <group>wheel</group>\n", indent);
        sb.AppendFormat("{0}  <ctime>{1}</ctime>\n", indent, isoNow);
        sb.AppendFormat("{0}  <mtime>{1}</mtime>\n", indent, isoNow);
        sb.AppendFormat("{0}  <atime>{1}</atime>\n", indent, isoNow);
        sb.AppendFormat("{0}  <data>\n", indent);
        sb.AppendFormat("{0}    <length>{1}</length>\n", indent, item.CompressedLength);
        sb.AppendFormat("{0}    <offset>{1}</offset>\n", indent, item.Offset);
        sb.AppendFormat("{0}    <size>{1}</size>\n", indent, item.UncompressedSize);
        sb.AppendFormat("{0}    <encoding style=\"{1}\"/>\n", indent, item.EncodingStyle);
        sb.AppendFormat("{0}    <archived-checksum style=\"sha1\">{1}</archived-checksum>\n", indent, item.ArchivedSha1);
        sb.AppendFormat("{0}    <extracted-checksum style=\"sha1\">{1}</extracted-checksum>\n", indent, item.ExtractedSha1);
        sb.AppendFormat("{0}  </data>\n", indent);
        sb.AppendFormat("{0}</file>\n", indent);
    }

    public static byte[] CompressZlibRfc1950(byte[] input)
    {
        using (MemoryStream ms = new MemoryStream())
        {
            // RFC 1950 Zlib header for 32K window Deflate default compression: 0x78 0x9C
            ms.WriteByte(0x78);
            ms.WriteByte(0x9C);
            using (DeflateStream ds = new DeflateStream(ms, CompressionLevel.Optimal, true))
            {
                ds.Write(input, 0, input.Length);
            }
            uint adler = ComputeAdler32(input);
            byte[] tr = new byte[4];
            WriteUInt32BE(tr, 0, adler);
            ms.Write(tr, 0, 4);
            return ms.ToArray();
        }
    }

    private static uint ComputeAdler32(byte[] data)
    {
        const uint ModAdler = 65521;
        uint a = 1, b = 0;
        for (int i = 0; i < data.Length; i++)
        {
            a = (a + data[i]) % ModAdler;
            b = (b + a) % ModAdler;
        }
        return (b << 16) | a;
    }

    private static string ComputeBytesSha1Hex(byte[] data)
    {
        using (SHA1 sha = SHA1.Create())
        {
            return ToLowerHex(sha.ComputeHash(data));
        }
    }

    private static string ComputeFileSha1Hex(string filePath)
    {
        using (SHA1 sha = SHA1.Create())
        using (FileStream fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            return ToLowerHex(sha.ComputeHash(fs));
        }
    }

    private static string ToLowerHex(byte[] hash)
    {
        StringBuilder sb = new StringBuilder(hash.Length * 2);
        for (int i = 0; i < hash.Length; i++)
            sb.AppendFormat("{0:x2}", hash[i]);
        return sb.ToString();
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

    private static void WriteCpioOdcHeader(Stream outStream, int ino, int mode, int nlink, long mtime, string name, long fileSize)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        int nameSize = nameBytes.Length + 1;
        string hdr = string.Format(
            "070707{0}{1}{2}{3}{4}{5}{6}{7}{8}{9}",
            ToOctalFixed(0, 6),
            ToOctalFixed(ino & 0x3FFFF, 6),
            ToOctalFixed(mode & 0xFFFF, 6),
            ToOctalFixed(0, 6),
            ToOctalFixed(0, 6),
            ToOctalFixed(nlink, 6),
            ToOctalFixed(0, 6),
            ToOctalFixed(mtime, 11),
            ToOctalFixed(nameSize, 6),
            ToOctalFixed(fileSize, 11));
        byte[] hdrBytes = Encoding.ASCII.GetBytes(hdr);
        if (hdrBytes.Length != 76)
            throw new InvalidOperationException("Invalid cpio odc header length: " + hdrBytes.Length);
        outStream.Write(hdrBytes, 0, 76);
        outStream.Write(nameBytes, 0, nameBytes.Length);
        outStream.WriteByte(0);
    }

    private static string ToOctalFixed(long value, int digits)
    {
        string oct = Convert.ToString(value, 8);
        if (oct.Length > digits)
            return oct.Substring(oct.Length - digits);
        return oct.PadLeft(digits, '0');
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

    private static string EscapeXml(string s)
    {
        return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
    }

    private static void WriteUInt16BE(byte[] buf, int offset, ushort val)
    {
        buf[offset] = (byte)(val >> 8);
        buf[offset + 1] = (byte)(val & 0xFF);
    }

    private static void WriteUInt32BE(byte[] buf, int offset, uint val)
    {
        buf[offset] = (byte)(val >> 24);
        buf[offset + 1] = (byte)((val >> 16) & 0xFF);
        buf[offset + 2] = (byte)((val >> 8) & 0xFF);
        buf[offset + 3] = (byte)(val & 0xFF);
    }

    private static void WriteInt64BE(byte[] buf, int offset, long val)
    {
        ulong u = (ulong)val;
        buf[offset] = (byte)(u >> 56);
        buf[offset + 1] = (byte)((u >> 48) & 0xFF);
        buf[offset + 2] = (byte)((u >> 40) & 0xFF);
        buf[offset + 3] = (byte)((u >> 32) & 0xFF);
        buf[offset + 4] = (byte)((u >> 24) & 0xFF);
        buf[offset + 5] = (byte)((u >> 16) & 0xFF);
        buf[offset + 6] = (byte)((u >> 8) & 0xFF);
        buf[offset + 7] = (byte)(u & 0xFF);
    }
}
'@
}

$RepoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $RepoRoot

function Write-BigEndianUInt32([System.IO.BinaryWriter]$bw, [uint32]$val) {
    $bytes = [BitConverter]::GetBytes($val)
    if ([BitConverter]::IsLittleEndian) { [Array]::Reverse($bytes) }
    $bw.Write($bytes)
}

function Convert-IcoToMacIcns([string]$icoPath, [string]$icnsOutPath) {
    # Extract PNG frames (16x16 -> icp4, 32x32 -> icp5, 256x256 -> ic08) from our multi-size .ico
    $raw = [System.IO.File]::ReadAllBytes($icoPath)
    $count = [BitConverter]::ToUInt16($raw, 4)
    $chunks = New-Object System.Collections.Generic.List[byte[]]

    for ($i = 0; $i -lt $count; $i++) {
        $entryOffset = 6 + ($i * 16)
        $w = $raw[$entryOffset]
        if ($w -eq 0) { $w = 256 }
        $dataLen = [BitConverter]::ToUInt32($raw, $entryOffset + 8)
        $dataOff = [BitConverter]::ToUInt32($raw, $entryOffset + 12)

        $osType = switch ($w) {
            16  { "icp4" }
            32  { "icp5" }
            256 { "ic08" }
            default { $null }
        }
        if (-not $osType) { continue }

        $ms = New-Object System.IO.MemoryStream
        $bw = New-Object System.IO.BinaryWriter($ms)
        $bw.Write([System.Text.Encoding]::ASCII.GetBytes($osType))
        Write-BigEndianUInt32 $bw ([uint32](8 + $dataLen))
        $bw.Write($raw, [int]$dataOff, [int]$dataLen)
        $bw.Flush()
        $chunks.Add($ms.ToArray())
        $ms.Dispose()
    }

    $totalLen = 8
    foreach ($ch in $chunks) { $totalLen += $ch.Length }

    $outDir = Split-Path -Parent $icnsOutPath
    if (-not (Test-Path $outDir)) { New-Item -ItemType Directory -Force -Path $outDir | Out-Null }

    $fs = [System.IO.File]::Create($icnsOutPath)
    try {
        $bwOut = New-Object System.IO.BinaryWriter($fs)
        $bwOut.Write([System.Text.Encoding]::ASCII.GetBytes("icns"))
        Write-BigEndianUInt32 $bwOut ([uint32]$totalLen)
        foreach ($ch in $chunks) { $bwOut.Write($ch) }
        $bwOut.Flush()
    } finally {
        $fs.Dispose()
    }
}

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

    [CrossSvnUnixPackager]::CreatePosixTarGz($outTarGzPath, $ep.ToArray(), $tg.ToArray(), $md.ToArray(), $tp.ToArray())
}

function Build-OrResolveWindowsOverlayDll([string]$repoRoot, [bool]$isWinHost) {
    $extDir = Join-Path $repoRoot "native/windows/CrossSvnExplorerExt"
    $prebuiltDll = Join-Path $extDir "bin/x64/CrossSvnShellExt.dll"

    if ($isWinHost) {
        $clExe = $null
        $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
        if (Test-Path -LiteralPath $vswhere) {
            $vsPath = & $vswhere -latest -products * -property installationPath 2>$null
            if ($vsPath) {
                $foundCl = Get-ChildItem -LiteralPath (Join-Path $vsPath "VC\Tools\MSVC") -Filter "cl.exe" -Recurse -ErrorAction SilentlyContinue |
                    Where-Object { $_.FullName -match 'Hostx64\\x64\\cl\.exe$' } |
                    Sort-Object FullName -Descending |
                    Select-Object -First 1
                if ($foundCl) { $clExe = $foundCl.FullName }
            }
        }

        if ($clExe) {
            $msvcBin = Split-Path -Parent $clExe
            $msvcRoot = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $msvcBin))
            $vcRuntimeLib = Join-Path $msvcRoot "lib\x64\libvcruntime.lib"
            $outBinDir = Join-Path $extDir "bin\x64"
            $impTemp = Join-Path ([System.IO.Path]::GetTempPath()) ("xsvn_implib_" + [guid]::NewGuid().ToString("N"))
            New-Item -ItemType Directory -Force -Path $outBinDir, $impTemp | Out-Null

            try {
                Write-Host "    正在编译原生 64 位 Windows 资源管理器状态角标扩展 (CrossSvnShellExt.dll)..." -ForegroundColor Cyan
                Set-Content -Path "$impTemp\kernel32.def" -Value @"
LIBRARY "KERNEL32.dll"
EXPORTS
    AcquireSRWLockExclusive
    AcquireSRWLockShared
    ReleaseSRWLockExclusive
    ReleaseSRWLockShared
    DisableThreadLibraryCalls
    GetModuleFileNameW
    GetEnvironmentVariableW
    GetFileAttributesW
    GetLastError
    Sleep
    GetTickCount64
    GetProcessHeap
    HeapAlloc
    HeapFree
    GlobalLock
    GlobalUnlock
    WaitNamedPipeW
    CreateFileW
    CreateEventW
    ResetEvent
    WriteFile
    ReadFile
    WaitForSingleObject
    GetOverlappedResult
    CancelIo
    CloseHandle
    WideCharToMultiByte
    MultiByteToWideChar
    CreateProcessW
"@
                Set-Content -Path "$impTemp\advapi32.def" -Value @"
LIBRARY "ADVAPI32.dll"
EXPORTS
    GetUserNameW
    RegCreateKeyExW
    RegSetValueExW
    RegOpenKeyExW
    RegDeleteValueW
    RegDeleteTreeW
    RegCloseKey
"@
                Set-Content -Path "$impTemp\shell32.def" -Value @"
LIBRARY "SHELL32.dll"
EXPORTS
    SHChangeNotify
    SHGetPathFromIDListW
    DragQueryFileW
"@
                Set-Content -Path "$impTemp\user32.def" -Value @"
LIBRARY "USER32.dll"
EXPORTS
    CreatePopupMenu
    DestroyMenu
    InsertMenuItemW
    LoadImageW
    DestroyIcon
    DrawIconEx
    GetSystemMetrics
"@
                Set-Content -Path "$impTemp\gdi32.def" -Value @"
LIBRARY "GDI32.dll"
EXPORTS
    CreateCompatibleDC
    DeleteDC
    CreateDIBSection
    SelectObject
    DeleteObject
"@
                Set-Content -Path "$impTemp\ole32.def" -Value @"
LIBRARY "OLE32.dll"
EXPORTS
    ReleaseStgMedium
"@
                & "$msvcBin\lib.exe" /nologo /MACHINE:X64 "/DEF:$impTemp\kernel32.def" "/OUT:$impTemp\kernel32.lib" | Out-Null
                & "$msvcBin\lib.exe" /nologo /MACHINE:X64 "/DEF:$impTemp\advapi32.def" "/OUT:$impTemp\advapi32.lib" | Out-Null
                & "$msvcBin\lib.exe" /nologo /MACHINE:X64 "/DEF:$impTemp\shell32.def" "/OUT:$impTemp\shell32.lib" | Out-Null
                & "$msvcBin\lib.exe" /nologo /MACHINE:X64 "/DEF:$impTemp\user32.def" "/OUT:$impTemp\user32.lib" | Out-Null
                & "$msvcBin\lib.exe" /nologo /MACHINE:X64 "/DEF:$impTemp\gdi32.def" "/OUT:$impTemp\gdi32.lib" | Out-Null
                & "$msvcBin\lib.exe" /nologo /MACHINE:X64 "/DEF:$impTemp\ole32.def" "/OUT:$impTemp\ole32.lib" | Out-Null

                $clOut = & "$msvcBin\cl.exe" /nologo /c /O2 /GS- /Gs1048576 /Zl /EHs-c- /GR- "$extDir\CrossSvnShellExt.cpp" "/Fo$impTemp\CrossSvnShellExt.obj" 2>&1
                if ($LASTEXITCODE -ne 0) {
                    $clOut | ForEach-Object { Write-Host "    [cl.exe] $_" -ForegroundColor Red }
                    throw "cl.exe compile CrossSvnShellExt.cpp failed"
                }

                $tempDll = Join-Path $impTemp "CrossSvnShellExt.dll"
                $linkOut = & "$msvcBin\link.exe" /nologo /DLL /MACHINE:X64 /NODEFAULTLIB /ENTRY:DllMain "/DEF:$extDir\CrossSvnShellExt.def" "/OUT:$tempDll" "$impTemp\CrossSvnShellExt.obj" "$impTemp\kernel32.lib" "$impTemp\advapi32.lib" "$impTemp\shell32.lib" "$impTemp\user32.lib" "$impTemp\gdi32.lib" "$impTemp\ole32.lib" $vcRuntimeLib 2>&1
                if ($LASTEXITCODE -ne 0) {
                    $linkOut | ForEach-Object { Write-Host "    [link.exe] $_" -ForegroundColor Red }
                    throw "link.exe CrossSvnShellExt.dll failed"
                }

                if (Test-Path -LiteralPath $prebuiltDll) {
                    try {
                        Remove-Item -Force -LiteralPath $prebuiltDll -ErrorAction Stop
                    } catch {
                        $staleDll = "$prebuiltDll.old_" + [guid]::NewGuid().ToString("N").Substring(0, 8)
                        Rename-Item -LiteralPath $prebuiltDll -NewName (Split-Path -Leaf $staleDll) -Force -ErrorAction SilentlyContinue
                    }
                }
                Copy-Item -Force -LiteralPath $tempDll -Destination $prebuiltDll
                Remove-Item -Force "$outBinDir\*.exp", "$outBinDir\*.lib", "$outBinDir\*.old_*" -ErrorAction SilentlyContinue
            } finally {
                Remove-Item -Recurse -Force -LiteralPath $impTemp -ErrorAction SilentlyContinue
            }
        }
    }

    if (Test-Path -LiteralPath $prebuiltDll) {
        return $prebuiltDll
    }
    return $null
}

function New-WindowsSetupInstaller(
    [string]$dotnetBin,
    [string]$repoRoot,
    [string]$configuration,
    [string]$appVersion,
    [string]$payloadZipPath,
    [string]$installerOutPath
) {
    $setupProj = Join-Path $repoRoot "src/CrossSvn.Setup/CrossSvn.Setup.csproj"
    $setupOutDir = Join-Path ([System.IO.Path]::GetTempPath()) ("xsvn_setup_stub_" + [guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Force -Path $setupOutDir | Out-Null

    try {
        & $dotnetBin build $setupProj -c $configuration -p:Version=$appVersion -o $setupOutDir
        if ($LASTEXITCODE -ne 0) { throw "编译 Windows 安装引导程序 (CrossSvn.Setup) 失败." }

        $stubExe = Join-Path $setupOutDir "CrossSvn.Setup.exe"
        if (-not (Test-Path -LiteralPath $stubExe)) {
            throw "未找到安装引导程序二进制文件: $stubExe"
        }

        if (Test-Path -LiteralPath $installerOutPath) {
            try {
                Remove-Item -Force -LiteralPath $installerOutPath -ErrorAction Stop
            } catch {
                $staleSetup = (Split-Path -Leaf $installerOutPath) + ".old_" + [guid]::NewGuid().ToString("N").Substring(0, 8)
                Rename-Item -LiteralPath $installerOutPath -NewName $staleSetup -Force -ErrorAction SilentlyContinue
            }
        }
        $installerParent = Split-Path -Parent $installerOutPath
        Remove-Item -Force "$installerParent\*.old_*" -ErrorAction SilentlyContinue

        $outFs = [System.IO.File]::Create($installerOutPath)
        try {
            $stubFs = [System.IO.File]::OpenRead($stubExe)
            try {
                $stubFs.CopyTo($outFs)
            } finally {
                $stubFs.Dispose()
            }

            $payloadOffset = [int64]$outFs.Position

            $zipFs = [System.IO.File]::OpenRead($payloadZipPath)
            try {
                $payloadLength = [int64]$zipFs.Length
                $zipFs.CopyTo($outFs)
            } finally {
                $zipFs.Dispose()
            }

            # Append 24-byte self-extracting trailer: [Int64 payloadOffset][Int64 payloadLength][ASCII "XSVNSET1"]
            $offsetBytes = [BitConverter]::GetBytes($payloadOffset)
            $lengthBytes = [BitConverter]::GetBytes($payloadLength)
            if (-not [BitConverter]::IsLittleEndian) {
                [Array]::Reverse($offsetBytes)
                [Array]::Reverse($lengthBytes)
            }
            $magicBytes = [System.Text.Encoding]::ASCII.GetBytes("XSVNSET1")

            $outFs.Write($offsetBytes, 0, 8)
            $outFs.Write($lengthBytes, 0, 8)
            $outFs.Write($magicBytes, 0, 8)
            $outFs.Flush()
        } finally {
            $outFs.Dispose()
        }
    } finally {
        if (Test-Path -LiteralPath $setupOutDir) {
            Remove-Item -Recurse -Force -LiteralPath $setupOutDir -ErrorAction SilentlyContinue
        }
    }
}

function New-MacOsPkgInstaller(
    [string]$rid,
    [string]$appVersion,
    [string]$stageDir,
    [string]$pkgOutPath
) {
    $tempWork = Join-Path ([System.IO.Path]::GetTempPath()) ("xsvn_mac_pkg_" + [guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Force -Path $tempWork | Out-Null

    try {
        $appBundleDir = Join-Path $stageDir "CrossSVN.app"
        $totalBytes = (Get-ChildItem -LiteralPath $appBundleDir -Recurse -File | Measure-Object -Property Length -Sum).Sum
        $installKb = [int][Math]::Max(1024, [Math]::Ceiling($totalBytes / 1024.0))

        # 1. Pack CrossSVN.app with 0755 executable permissions into CrossSVN.tar.gz
        $appPayloadTarGz = Join-Path $tempWork "CrossSVN.tar.gz"
        New-PosixTarGzFromItems -outTarGzPath $appPayloadTarGz -baseDir $stageDir -childNames @("CrossSVN.app")

        # 2. Create postinstall script (handles /Applications deployment, Gatekeeper xattr/codesign, CLI symlinks & console-user Finder Services)
        $postinstallPath = Join-Path $tempWork "postinstall"
        $postinstallSh = @'
#!/bin/bash
set -e
SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
TARGET_APP="/Applications/CrossSVN.app"

pkill -f "/Applications/CrossSVN.app/Contents/MacOS/xsvn-daemon" >/dev/null 2>&1 || true
pkill -f "/Applications/CrossSVN.app/Contents/MacOS/CrossSVN" >/dev/null 2>&1 || true
pkill -f "/Applications/CrossSVN.app/Contents/MacOS/xsvn-gui" >/dev/null 2>&1 || true

rm -rf "$TARGET_APP"
tar -xzf "$SCRIPT_DIR/CrossSVN.tar.gz" -C "/Applications"

chown -R root:wheel "$TARGET_APP" >/dev/null 2>&1 || true
chmod -R a+rX "$TARGET_APP" >/dev/null 2>&1 || true
chmod 755 "$TARGET_APP/Contents/MacOS/CrossSVN" \
          "$TARGET_APP/Contents/MacOS/xsvn-daemon" \
          "$TARGET_APP/Contents/MacOS/xsubwcrev" \
          "$TARGET_APP/Contents/MacOS/uninstall-crosssvn"

xattr -cr "$TARGET_APP" >/dev/null 2>&1 || true
if command -v codesign >/dev/null 2>&1; then
    codesign --force --deep --sign - "$TARGET_APP" >/dev/null 2>&1 || true
fi

mkdir -p /usr/local/bin
rm -f /usr/local/bin/xsvn-gui >/dev/null 2>&1 || true
ln -sf "$TARGET_APP/Contents/MacOS/CrossSVN" /usr/local/bin/CrossSVN >/dev/null 2>&1 || true
ln -sf "$TARGET_APP/Contents/MacOS/xsubwcrev" /usr/local/bin/xsubwcrev >/dev/null 2>&1 || true
ln -sf "$TARGET_APP/Contents/MacOS/uninstall-crosssvn" /usr/local/bin/crosssvn-uninstall >/dev/null 2>&1 || true

LSREG="/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister"
if [ -x "$LSREG" ]; then
    "$LSREG" -f "$TARGET_APP" >/dev/null 2>&1 || true
fi

CONSOLE_USER="$(stat -f '%Su' /dev/console 2>/dev/null || echo "${SUDO_USER:-}")"
if [ -n "$CONSOLE_USER" ] && [ "$CONSOLE_USER" != "root" ] && [ "$CONSOLE_USER" != "loginwindow" ] && [ "$CONSOLE_USER" != "_mbsetupuser" ]; then
    CONSOLE_HOME="$(dscl . -read "/Users/$CONSOLE_USER" NFSHomeDirectory 2>/dev/null | awk '{print $2}')"
    if [ -n "$CONSOLE_HOME" ] && [ -d "$CONSOLE_HOME/Library/Services" ]; then
        rm -rf "$CONSOLE_HOME/Library/Services/CrossSVN - "*.workflow >/dev/null 2>&1 || true
    fi
    su -l "$CONSOLE_USER" -c "\"$TARGET_APP/Contents/MacOS/xsvn-daemon\" --install-menu \"$TARGET_APP/Contents/MacOS/CrossSVN\" --no-daemon" </dev/null >/dev/null 2>&1 || true
    su -l "$CONSOLE_USER" -c "\"$TARGET_APP/Contents/MacOS/xsvn-daemon\" --install-overlays \"$TARGET_APP/Contents/MacOS\" --no-daemon" </dev/null >/dev/null 2>&1 || true
fi

exit 0
'@ -replace "`r`n", "`n"
        $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
        [System.IO.File]::WriteAllText($postinstallPath, $postinstallSh, $utf8NoBom)

        # 3. Assemble Scripts cpio.gz (070707 odc format with 0755 on ./postinstall)
        $scriptsCpioGz = Join-Path $tempWork "Scripts"
        [CrossSvnUnixPackager]::CreateCpioOdcGz(
            $scriptsCpioGz,
            @(".", "./postinstall", "./CrossSVN.tar.gz"),
            @("", $postinstallPath, $appPayloadTarGz),
            @(493, 493, 420), # 0755, 0755, 0644
            @(5, 0, 0)
        )

        $archLabel = if ($rid -eq "osx-arm64") { "Apple Silicon (arm64)" } else { "Intel (x86_64)" }
        $hostArchAttr = if ($rid -eq "osx-arm64") { "arm64" } else { "x86_64,arm64" }

        $packageInfoXml = @"
<?xml version="1.0" encoding="utf-8"?>
<pkg-info overwrite-permissions="true" relocatable="false" identifier="io.crosssvn.desktop" postinstall-action="none" version="$appVersion" format-version="2" generator-version="InstallCmds-831" install-location="/" auth="root">
    <payload numberOfFiles="0" installKBytes="$installKb"/>
    <scripts>
        <postinstall file="./postinstall"/>
    </scripts>
</pkg-info>
"@ -replace "`r`n", "`n"

        $distributionXml = @"
<?xml version="1.0" encoding="utf-8" standalone="no"?>
<installer-gui-script minSpecVersion="1">
    <title>CrossSVN v$appVersion ($archLabel)</title>
    <organization>io.crosssvn</organization>
    <options customize="never" require-scripts="false" rootVolumeOnly="true" hostArchitectures="$hostArchAttr"/>
    <welcome file="welcome.html" mime-type="text/html"/>
    <conclusion file="conclusion.html" mime-type="text/html"/>
    <choices-outline>
        <line choice="default">
            <line choice="io.crosssvn.desktop"/>
        </line>
    </choices-outline>
    <choice id="default"/>
    <choice id="io.crosssvn.desktop" visible="false">
        <pkg-ref id="io.crosssvn.desktop"/>
    </choice>
    <pkg-ref id="io.crosssvn.desktop" version="$appVersion" installKBytes="$installKb" auth="Root" onConclusion="none">#CrossSVNComponent.pkg</pkg-ref>
</installer-gui-script>
"@ -replace "`r`n", "`n"

        $commonCss = @"
<style>
:root { color-scheme: light dark; }
body { font-family: -apple-system, BlinkMacSystemFont, "PingFang SC", "Helvetica Neue", sans-serif; font-size: 13px; line-height: 1.65; color: #1e293b; margin: 12px 16px; }
h2 { font-size: 17px; margin: 0 0 10px 0; color: #0f172a; }
ul { padding-left: 20px; margin: 8px 0; }
li { margin-bottom: 5px; }
code { font-family: Menlo, Monaco, monospace; font-size: 12px; background: rgba(148, 163, 184, 0.2); padding: 2px 5px; border-radius: 4px; }
.tip { margin-top: 12px; padding: 9px 12px; border-radius: 6px; background: rgba(37, 99, 235, 0.08); border: 1px solid rgba(37, 99, 235, 0.25); font-size: 12px; }
@media (prefers-color-scheme: dark) {
    body { color: #e2e8f0; }
    h2 { color: #f8fafc; }
    .tip { background: rgba(59, 130, 246, 0.16); border-color: rgba(96, 165, 250, 0.35); }
}
</style>
"@

        $zhWelcomeHtml = @"
<!DOCTYPE html><html><head><meta charset="utf-8"/>$commonCss</head><body>
<h2>欢迎安装 CrossSVN v$appVersion</h2>
<p><b>CrossSVN</b> 是一款免安装 .NET 运行时的现代化跨平台图形化 SVN 客户端（适用架构：<code>$archLabel</code>）。</p>
<p>本安装向导将自动为您完成以下配置：</p>
<ul>
  <li>安装应用程序包至 <code>/Applications/CrossSVN.app</code> 并自动完成签名与隔离属性解除；</li>
  <li>为当前登录用户启用 macOS 原生 <b>访达 (Finder) FinderSync</b> 动态右键菜单与状态角标扩展；</li>
  <li>注册 <code>tsvncmd://</code> 与 <code>xsvncmd://</code> URI 协议及命令行入口（<code>CrossSVN</code> / <code>xsubwcrev</code> / <code>crosssvn-uninstall</code>）。</li>
</ul>
<div class="tip">提示：运行 SVN 仓库操作需本机装有 Subversion 命令行内核（可通过 <code>brew install subversion</code> 安装，或在客户端「偏好设置」指定路径）。</div>
</body></html>
"@ -replace "`r`n", "`n"

        $zhConclusionHtml = @"
<!DOCTYPE html><html><head><meta charset="utf-8"/>$commonCss</head><body>
<h2>✓ CrossSVN v$appVersion 已安装完成！</h2>
<ul>
  <li>现在可直接从 <b>启动台 / 应用程序 -> CrossSVN</b> 打开控制中心；</li>
  <li>或在 <b>访达 (Finder)</b> 中右键点击任意文件/文件夹直接调用 CrossSVN 智能动态菜单；</li>
  <li>如需卸载，可随时在终端运行 <code>crosssvn-uninstall</code> 打开图形化卸载向导。</li>
</ul>
<div class="tip">若尚未安装系统 <code>svn</code> 命令行，请在终端执行：<code>brew install subversion</code></div>
</body></html>
"@ -replace "`r`n", "`n"

        $enWelcomeHtml = @"
<!DOCTYPE html><html><head><meta charset="utf-8"/>$commonCss</head><body>
<h2>Welcome to CrossSVN v$appVersion Setup</h2>
<p><b>CrossSVN</b> is a self-contained graphical Subversion client for macOS (<code>$archLabel</code>) featuring built-in 3-way merge, image/spreadsheet diff, and Finder context menus.</p>
<ul>
  <li>Installs <code>/Applications/CrossSVN.app</code> and configures Gatekeeper trust;</li>
  <li>Enables native <b>FinderSync</b> dynamic context menu and status badge extension;</li>
  <li>Installs CLI symlinks (<code>CrossSVN</code>, <code>xsubwcrev</code>, <code>crosssvn-uninstall</code>) in <code>/usr/local/bin</code>.</li>
</ul>
<div class="tip">Note: Subversion CLI (<code>svn</code>) is required at runtime (install via <code>brew install subversion</code>).</div>
</body></html>
"@ -replace "`r`n", "`n"

        $enConclusionHtml = @"
<!DOCTYPE html><html><head><meta charset="utf-8"/>$commonCss</head><body>
<h2>✓ CrossSVN v$appVersion Installed Successfully!</h2>
<ul>
  <li>Launch <b>CrossSVN</b> from <b>/Applications</b> or Launchpad;</li>
  <li>Right-click any folder or file in <b>Finder -> Services</b> to run SVN operations directly;</li>
  <li>To uninstall later, run <code>crosssvn-uninstall</code> in Terminal.</li>
</ul>
</body></html>
"@ -replace "`r`n", "`n"

        if (Test-Path -LiteralPath $pkgOutPath) { Remove-Item -Force -LiteralPath $pkgOutPath }
        [CrossSvnUnixPackager]::CreateMacProductPkg(
            $pkgOutPath,
            $distributionXml,
            $zhWelcomeHtml,
            $zhConclusionHtml,
            $enWelcomeHtml,
            $enConclusionHtml,
            $packageInfoXml,
            $scriptsCpioGz
        )
    } finally {
        if (Test-Path -LiteralPath $tempWork) {
            Remove-Item -Recurse -Force -LiteralPath $tempWork -ErrorAction SilentlyContinue
        }
    }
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
rm -f "\$HOME/.local/bin/CrossSVN" "\$HOME/.local/bin/crosssvn" "\$HOME/.local/bin/xsvn-gui" "\$HOME/.local/bin/xsvn-daemon" "\$HOME/.local/bin/xsubwcrev" "\$HOME/.local/bin/crosssvn-uninstall"
rm -f "\$HOME/.local/share/applications/crosssvn.desktop" "\$HOME/Desktop/CrossSVN.desktop" "\$HOME/桌面/CrossSVN.desktop"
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
StartupWMClass=CrossSVN"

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
    echo "提示: 未检测到系统 svn 命令，建议执行: sudo apt install subversion (或 dnf/pacman)"
fi
echo "✓ CrossSVN v$APP_VERSION 安装完成！运行 CrossSVN 启动，或运行 crosssvn-uninstall 卸载。"
exit 0
__CROSSSVN_PAYLOAD_BELOW__
'@
    $stubScript = $stubScript.Replace("__APP_VER__", $appVersion)
    if (Test-Path -LiteralPath $runOutPath) { Remove-Item -Force -LiteralPath $runOutPath }
    [CrossSvnUnixPackager]::CreateSelfExtractingRun($runOutPath, $stubScript, $payloadTarGzPath)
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
Recommends: subversion
Suggests: nemo-python, python3-nautilus
Maintainer: CrossSVN <noreply@crosssvn.io>
Homepage: https://github.com/arrxi/xsvn-gui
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
chmod 755 /opt/crosssvn/CrossSVN /opt/crosssvn/xsvn-daemon /opt/crosssvn/xsubwcrev 2>/dev/null || true
ln -sf /opt/crosssvn/CrossSVN /usr/bin/CrossSVN
ln -sf /opt/crosssvn/CrossSVN /usr/bin/crosssvn
ln -sf /opt/crosssvn/xsvn-daemon /usr/bin/xsvn-daemon
ln -sf /opt/crosssvn/xsubwcrev /usr/bin/xsubwcrev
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
rm -f /usr/bin/CrossSVN /usr/bin/crosssvn /usr/bin/xsvn-gui /usr/bin/xsvn-daemon /usr/bin/xsubwcrev
exit 0
'@ -replace "`r`n", "`n"
        [System.IO.File]::WriteAllText($prermFile, $prermText, $utf8NoBom)

        $controlTarGz = Join-Path $tempDeb "control.tar.gz"
        [CrossSvnUnixPackager]::CreatePosixTarGz(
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
'@ -replace "`r`n", "`n"
        [System.IO.File]::WriteAllText($desktopFile, $desktopText, $utf8NoBom)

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

        # Include /usr/bin symlinks directly in data.tar.gz as well so dpkg tracks them cleanly
        $ep.Add("./usr/bin/CrossSVN"); $tg.Add("/opt/crosssvn/CrossSVN"); $md.Add(511); $tp.Add(2)
        $ep.Add("./usr/bin/crosssvn"); $tg.Add("/opt/crosssvn/CrossSVN"); $md.Add(511); $tp.Add(2)
        $ep.Add("./usr/bin/xsvn-daemon"); $tg.Add("/opt/crosssvn/xsvn-daemon"); $md.Add(511); $tp.Add(2)
        $ep.Add("./usr/bin/xsubwcrev"); $tg.Add("/opt/crosssvn/xsubwcrev"); $md.Add(511); $tp.Add(2)

        $dataTarGz = Join-Path $tempDeb "data.tar.gz"
        [CrossSvnUnixPackager]::CreatePosixTarGz($dataTarGz, $ep.ToArray(), $tg.ToArray(), $md.ToArray(), $tp.ToArray())

        if (Test-Path -LiteralPath $debOutPath) { Remove-Item -Force -LiteralPath $debOutPath }
        [CrossSvnUnixPackager]::CreateDebPackage($debOutPath, $controlTarGz, $dataTarGz)
    } finally {
        if (Test-Path -LiteralPath $tempDeb) {
            Remove-Item -Recurse -Force -LiteralPath $tempDeb -ErrorAction SilentlyContinue
        }
    }
}

function Stop-StageDaemonProcesses([string]$targetDir) {
    if (-not (Test-Path -LiteralPath $targetDir)) { return }
    $normDir = ([System.IO.Path]::GetFullPath($targetDir)).TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
    foreach ($procName in @("xsvn-daemon", "xsubwcrev")) {
        foreach ($p in (Get-Process -Name $procName -ErrorAction SilentlyContinue)) {
            try {
                $mod = $p.MainModule.FileName
                if ($mod -and ([System.IO.Path]::GetFullPath($mod)).StartsWith($normDir, [StringComparison]::OrdinalIgnoreCase)) {
                    Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
                }
            } catch { }
        }
    }
}

function Sync-DirectoryUnlockSafe([string]$sourceDir, [string]$destDir) {
    New-Item -ItemType Directory -Force -Path $destDir | Out-Null
    Get-ChildItem -LiteralPath $destDir -Filter "*.old_*" -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

    $srcRoot = ([System.IO.Path]::GetFullPath($sourceDir)).TrimEnd('\', '/')
    foreach ($item in (Get-ChildItem -LiteralPath $srcRoot -Recurse -Force)) {
        $rel = $item.FullName.Substring($srcRoot.Length).TrimStart('\', '/')
        $dstPath = Join-Path $destDir $rel
        if ($item.PSIsContainer) {
            New-Item -ItemType Directory -Force -Path $dstPath | Out-Null
        } else {
            $parent = Split-Path -Parent $dstPath
            if ($parent) { New-Item -ItemType Directory -Force -Path $parent | Out-Null }
            try {
                Copy-Item -LiteralPath $item.FullName -Destination $dstPath -Force -ErrorAction Stop
            } catch {
                $bak = "$dstPath.old_$([guid]::NewGuid().ToString('N').Substring(0, 8))"
                Move-Item -LiteralPath $dstPath -Destination $bak -Force -ErrorAction SilentlyContinue
                Copy-Item -LiteralPath $item.FullName -Destination $dstPath -Force
            }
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
    $AppIco = Join-Path $RepoRoot "src/CrossSvn.Gui/Assets/Icons/app.ico"
    $AppPng = Join-Path $RepoRoot "src/CrossSvn.Gui/Assets/Icons/app.png"
    $MacIcns = Join-Path $RepoRoot "src/CrossSvn.Gui/Assets/Icons/AppIcon.icns"

    Write-Host "==> [0] 使用 .NET SDK: $DotnetSdkVerText ($DotnetBin)" -ForegroundColor Cyan
    Write-Host "==> [1] 正在生成原生 macOS AppIcon.icns 图标文件..." -ForegroundColor Cyan
    Convert-IcoToMacIcns -icoPath $AppIco -icnsOutPath $MacIcns

    $ResolvedTargets = $Targets | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne "" }

    foreach ($rid in $ResolvedTargets) {
        Write-Host "`n==> [构建 $rid] 正在交叉编译自包含发行包..." -ForegroundColor Green
        $finalStageDir = Join-Path $DistFull $rid
        $useTempBuildStage = $false
        $stageDir = $finalStageDir

        if ($IsWinHost -and $rid.StartsWith("win-")) {
            Stop-StageDaemonProcesses -targetDir $finalStageDir
        }

        if (Test-Path -LiteralPath $finalStageDir) {
            try {
                Remove-Item -Recurse -Force -LiteralPath $finalStageDir -ErrorAction Stop
            } catch {
                Write-Host "    提示: $finalStageDir 中有正在运行的进程占用部分文件，自动启用独立临时目录完成构建打包..." -ForegroundColor Yellow
                $stageDir = Join-Path ([System.IO.Path]::GetTempPath()) ("xsvn_stage_" + $rid + "_" + [guid]::NewGuid().ToString("N").Substring(0, 8))
                $useTempBuildStage = $true
            }
        }
        New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

        if ($rid.StartsWith("osx-")) {
            # Assemble complete macOS CrossSVN.app bundle (works on Windows, macOS, and Linux)
            $appBundle = Join-Path $stageDir "CrossSVN.app"
            $macOsBinDir = Join-Path $appBundle "Contents/MacOS"
            $macResDir = Join-Path $appBundle "Contents/Resources"
            New-Item -ItemType Directory -Force -Path $macOsBinDir | Out-Null
            New-Item -ItemType Directory -Force -Path $macResDir | Out-Null

            & $DotnetBin publish "src/CrossSvn.Gui/CrossSvn.Gui.csproj" -c $Configuration -r $rid --self-contained true -p:DebugType=None -p:DebugSymbols=false -o $macOsBinDir
            if ($LASTEXITCODE -ne 0) { throw "dotnet publish Gui failed for $rid" }
            & $DotnetBin publish "src/CrossSvn.Daemon/CrossSvn.Daemon.csproj" -c $Configuration -r $rid --self-contained true -p:DebugType=None -p:DebugSymbols=false -o $macOsBinDir
            if ($LASTEXITCODE -ne 0) { throw "dotnet publish Daemon failed for $rid" }
            & $DotnetBin publish "src/CrossSvn.SubWcRev/CrossSvn.SubWcRev.csproj" -c $Configuration -r $rid --self-contained true -p:DebugType=None -p:DebugSymbols=false -o $macOsBinDir
            if ($LASTEXITCODE -ne 0) { throw "dotnet publish SubWcRev failed for $rid" }

            Copy-Item -Force $MacIcns (Join-Path $macResDir "AppIcon.icns")
            Copy-Item -Force $AppPng (Join-Path $macResDir "app.png")

            $utf8NoBom = New-Object System.Text.UTF8Encoding($false)

            # Embed GUI/CLI uninstaller inside CrossSVN.app/Contents/MacOS/uninstall-crosssvn
            $macUninsSh = @'
#!/usr/bin/env bash
set -e
BIN_DIR="$(cd "$(dirname "$0")" && pwd)"
APP_BUNDLE="$(cd "$BIN_DIR/../.." && pwd)"

if [ "${1:-}" != "--silent" ] && [ "${1:-}" != "-q" ] && [ -x "$BIN_DIR/CrossSVN" ]; then
    exec "$BIN_DIR/CrossSVN" --command uninstall-wizard --path "$APP_BUNDLE"
fi

echo "==> 正在卸载 CrossSVN ($APP_BUNDLE)..."
[ -x "$BIN_DIR/xsvn-daemon" ] && "$BIN_DIR/xsvn-daemon" --uninstall-menu >/dev/null 2>&1 || true
rm -f /usr/local/bin/CrossSVN /usr/local/bin/crosssvn /usr/local/bin/xsvn-gui /usr/local/bin/xsubwcrev /usr/local/bin/crosssvn-uninstall 2>/dev/null || true
rm -f "$HOME/.local/bin/CrossSVN" "$HOME/.local/bin/crosssvn" "$HOME/.local/bin/xsvn-gui" "$HOME/.local/bin/xsvn-daemon" "$HOME/.local/bin/xsubwcrev" "$HOME/.local/bin/crosssvn-uninstall" 2>/dev/null || true
rm -rf "$HOME/Desktop/CrossSVN.app" 2>/dev/null || true
( sleep 1; rm -rf "$APP_BUNDLE" ) >/dev/null 2>&1 &
echo "✓ CrossSVN 卸载完成！"
'@ -replace "`r`n", "`n"
            [System.IO.File]::WriteAllText((Join-Path $macOsBinDir "uninstall-crosssvn"), $macUninsSh, $utf8NoBom)

            $infoPlist = @"
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleName</key>
    <string>CrossSVN</string>
    <key>CFBundleDisplayName</key>
    <string>CrossSVN</string>
    <key>CFBundleIdentifier</key>
    <string>io.crosssvn.desktop</string>
    <key>CFBundleVersion</key>
    <string>$AppVersion</string>
    <key>CFBundleShortVersionString</key>
    <string>$AppVersion</string>
    <key>CFBundleExecutable</key>
    <string>CrossSVN</string>
    <key>CFBundleIconFile</key>
    <string>AppIcon</string>
    <key>CFBundlePackageType</key>
    <string>APPL</string>
    <key>NSHighResolutionCapable</key>
    <true/>
    <key>CFBundleURLTypes</key>
    <array>
        <dict>
            <key>CFBundleURLName</key>
            <string>CrossSVN Command URI</string>
            <key>CFBundleURLSchemes</key>
            <array>
                <string>tsvncmd</string>
                <string>xsvncmd</string>
            </array>
        </dict>
    </array>
</dict>
</plist>
"@
            [System.IO.File]::WriteAllText((Join-Path $appBundle "Contents/Info.plist"), $infoPlist, $utf8NoBom)

            if (-not $IsWinHost) {
                & chmod +x (Join-Path $macOsBinDir "CrossSVN") (Join-Path $macOsBinDir "xsvn-daemon") (Join-Path $macOsBinDir "xsubwcrev") (Join-Path $macOsBinDir "uninstall-crosssvn")
            }
            if ($IsMacHost) {
                # Compile native macOS FinderSync App Extension (.appex) when Swift toolchain is present on Mac host
                $swiftSrc = Join-Path $RepoRoot "native/macos/CrossSvnFinderSync/FinderSync.swift"
                $appexPlist = Join-Path $RepoRoot "native/macos/CrossSvnFinderSync/Info.plist"
                $appexEnt = Join-Path $RepoRoot "native/macos/CrossSvnFinderSync/CrossSvnFinderSync.entitlements"
                if ((Test-Path -LiteralPath $swiftSrc) -and (Get-Command "xcrun" -ErrorAction SilentlyContinue)) {
                    $swiftArch = if ($rid -eq "osx-arm64") { "arm64-apple-macos12.0" } else { "x86_64-apple-macos12.0" }
                    $appexDir = Join-Path $appBundle "Contents/PlugIns/CrossSvnFinderSync.appex"
                    $appexMacOs = Join-Path $appexDir "Contents/MacOS"
                    New-Item -ItemType Directory -Force -Path $appexMacOs | Out-Null
                    $plistTxt = ([System.IO.File]::ReadAllText($appexPlist, [System.Text.Encoding]::UTF8)) -replace '0\.1\.0', $AppVersion
                    [System.IO.File]::WriteAllText((Join-Path $appexDir "Contents/Info.plist"), $plistTxt, $utf8NoBom)
                    & xcrun swiftc -O -parse-as-library -target $swiftArch -Xlinker -e -Xlinker _NSExtensionMain -framework Foundation -framework Cocoa -framework FinderSync $swiftSrc -o (Join-Path $appexMacOs "CrossSvnFinderSync")
                    if ($LASTEXITCODE -eq 0) {
                        & chmod +x (Join-Path $appexMacOs "CrossSvnFinderSync")
                        if (Test-Path -LiteralPath $appexEnt) {
                            & codesign --force --sign - --entitlements $appexEnt $appexDir
                        } else {
                            & codesign --force --sign - $appexDir
                        }
                        if ($LASTEXITCODE -ne 0) { throw "codesign failed for $appexDir" }
                        Write-Host "    已嵌入原生 macOS FinderSync 状态角标扩展: CrossSvnFinderSync.appex" -ForegroundColor Cyan
                    } else {
                        Write-Warning "    编译 CrossSvnFinderSync.appex 失败，将跳过角标扩展嵌入。"
                        Remove-Item -Recurse -Force -LiteralPath (Join-Path $appBundle "Contents/PlugIns") -ErrorAction SilentlyContinue
                    }
                }

                # 1) Deep-sign all nested .NET dylibs/binaries first, then 2) re-sign FinderSync.appex with its App Sandbox entitlements,
                # and 3) re-seal outer CrossSVN.app WITHOUT --deep so the appex entitlements stay intact!
                & codesign --force --deep --sign - $appBundle
                if ($LASTEXITCODE -ne 0) { throw "codesign --deep failed for $appBundle" }

                $appexFinal = Join-Path $appBundle "Contents/PlugIns/CrossSvnFinderSync.appex"
                if (Test-Path -LiteralPath $appexFinal) {
                    if (Test-Path -LiteralPath $appexEnt) {
                        & codesign --force --sign - --entitlements $appexEnt $appexFinal
                    } else {
                        & codesign --force --sign - $appexFinal
                    }
                    if ($LASTEXITCODE -ne 0) { throw "codesign failed for $appexFinal" }
                    & codesign --force --sign - $appBundle
                    if ($LASTEXITCODE -ne 0) { throw "final outer codesign failed for $appBundle" }
                }
            }

            # Create LF-normalized macOS one-click installer script (`install-macos.sh`) for portable archive users
            $macSetupSh = @'
#!/usr/bin/env bash
set -e
cd "$(dirname "$0")"

echo "==> [1/4] 正在解除 macOS Gatekeeper 隔离属性并赋予可执行权限..."
xattr -cr ./CrossSVN.app || true
chmod +x ./CrossSVN.app/Contents/MacOS/CrossSVN
chmod +x ./CrossSVN.app/Contents/MacOS/xsvn-daemon
chmod +x ./CrossSVN.app/Contents/MacOS/xsubwcrev
chmod +x ./CrossSVN.app/Contents/MacOS/uninstall-crosssvn

TARGET_APP="/Applications/CrossSVN.app"
if [ -w "/Applications" ]; then
    echo "==> [2/4] 正在安装至 /Applications/CrossSVN.app ..."
    rm -rf "$TARGET_APP"
    cp -R ./CrossSVN.app "$TARGET_APP"
else
    TARGET_APP="$HOME/Applications/CrossSVN.app"
    mkdir -p "$HOME/Applications"
    echo "==> [2/4] 正在安装至 $TARGET_APP ..."
    rm -rf "$TARGET_APP"
    cp -R ./CrossSVN.app "$TARGET_APP"
fi

echo "==> [3/4] 正在启用 macOS 原生 FinderSync 动态右键菜单与状态角标扩展..."
rm -rf "$HOME/Library/Services/CrossSVN - "*.workflow >/dev/null 2>&1 || true
"$TARGET_APP/Contents/MacOS/xsvn-daemon" --install-menu "$TARGET_APP/Contents/MacOS/CrossSVN" || true
"$TARGET_APP/Contents/MacOS/xsvn-daemon" --install-overlays "$TARGET_APP/Contents/MacOS" || true

if ! command -v svn >/dev/null 2>&1 && [ ! -x "/opt/homebrew/bin/svn" ] && [ ! -x "/usr/local/bin/svn" ]; then
    echo "提示: 未检测到系统 svn 命令，建议执行: brew install subversion"
else
    echo "==> [4/4] 已检测到本地 Subversion 环境！"
fi

echo "安装完成！现在可直接打开「应用程序 -> CrossSVN」，或在访达任意文件/文件夹直接右键使用 CrossSVN 动态菜单。"
'@ -replace "`r`n", "`n"
            $installShPath = Join-Path $stageDir "install-macos.sh"
            [System.IO.File]::WriteAllText($installShPath, $macSetupSh, $utf8NoBom)
            if (-not $IsWinHost) { & chmod +x $installShPath }

            # Portable .tar.gz with true POSIX 0755 executable bits baked in even when built on Windows NTFS
            $archivePath = Join-Path $DistFull "CrossSVN-$rid.tar.gz"
            if (Test-Path $archivePath) { Remove-Item -Force $archivePath }
            New-PosixTarGzFromItems -outTarGzPath $archivePath -baseDir $stageDir -childNames @("CrossSVN.app", "install-macos.sh")
            Write-Host "    已打包便携压缩包: $archivePath" -ForegroundColor Yellow

            if (-not $SkipInstaller) {
                $pkgPath = Join-Path $DistFull "CrossSVN-Setup-$rid.pkg"
                Write-Host "    正在封装 macOS 原生安装程序: $pkgPath ..." -ForegroundColor Cyan
                New-MacOsPkgInstaller -rid $rid -appVersion $AppVersion -stageDir $stageDir -pkgOutPath $pkgPath
                Write-Host "    已生成安装程序: $pkgPath" -ForegroundColor Yellow
            }
        }
        elseif ($rid.StartsWith("linux-")) {
            & $DotnetBin publish "src/CrossSvn.Gui/CrossSvn.Gui.csproj" -c $Configuration -r $rid --self-contained true -p:DebugType=None -p:DebugSymbols=false -o $stageDir
            if ($LASTEXITCODE -ne 0) { throw "dotnet publish Gui failed for $rid" }
            & $DotnetBin publish "src/CrossSvn.Daemon/CrossSvn.Daemon.csproj" -c $Configuration -r $rid --self-contained true -p:DebugType=None -p:DebugSymbols=false -o $stageDir
            if ($LASTEXITCODE -ne 0) { throw "dotnet publish Daemon failed for $rid" }
            & $DotnetBin publish "src/CrossSvn.SubWcRev/CrossSvn.SubWcRev.csproj" -c $Configuration -r $rid --self-contained true -p:DebugType=None -p:DebugSymbols=false -o $stageDir
            if ($LASTEXITCODE -ne 0) { throw "dotnet publish SubWcRev failed for $rid" }
            Copy-Item -Force $AppPng (Join-Path $stageDir "app.png")
            $nautilusPySrc = Join-Path $RepoRoot "native/linux/crosssvn_nautilus.py"
            if (Test-Path -LiteralPath $nautilusPySrc) {
                Copy-Item -Force -LiteralPath $nautilusPySrc (Join-Path $stageDir "crosssvn_nautilus.py")
            }
            $nemoPySrc = Join-Path $RepoRoot "native/linux/crosssvn_nemo.py"
            if (Test-Path -LiteralPath $nemoPySrc) {
                Copy-Item -Force -LiteralPath $nemoPySrc (Join-Path $stageDir "crosssvn_nemo.py")
            }

            $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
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
Exec="$APP_DIR/CrossSVN"
Icon=$APP_DIR/app.png
Terminal=false
Type=Application
Categories=Development;RevisionControl;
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
        else {
            # Windows self-contained distribution
            & $DotnetBin publish "src/CrossSvn.Gui/CrossSvn.Gui.csproj" -c $Configuration -r $rid --self-contained true -p:DebugType=None -p:DebugSymbols=false -o $stageDir
            if ($LASTEXITCODE -ne 0) { throw "dotnet publish Gui failed for $rid" }
            & $DotnetBin publish "src/CrossSvn.Daemon/CrossSvn.Daemon.csproj" -c $Configuration -r $rid --self-contained true -p:DebugType=None -p:DebugSymbols=false -o $stageDir
            if ($LASTEXITCODE -ne 0) { throw "dotnet publish Daemon failed for $rid" }
            & $DotnetBin publish "src/CrossSvn.SubWcRev/CrossSvn.SubWcRev.csproj" -c $Configuration -r $rid --self-contained true -p:DebugType=None -p:DebugSymbols=false -o $stageDir
            if ($LASTEXITCODE -ne 0) { throw "dotnet publish SubWcRev failed for $rid" }

            $winOverlayDll = Build-OrResolveWindowsOverlayDll -repoRoot $RepoRoot -isWinHost $IsWinHost
            if ($winOverlayDll -and (Test-Path -LiteralPath $winOverlayDll)) {
                Copy-Item -Force -LiteralPath $winOverlayDll (Join-Path $stageDir "CrossSvnShellExt.dll")
            }

            $installBat = "@echo off`r`nchcp 65001 >nul`r`n`"%~dp0xsvn-daemon.exe`" --install-menu `"%~dp0CrossSVN.exe`"`r`npause`r`n"
            $overlayBat = "@echo off`r`nchcp 65001 >nul`r`npowershell -NoProfile -ExecutionPolicy Bypass -Command `"Start-Process -FilePath '%~dp0xsvn-daemon.exe' -ArgumentList '--install-overlays','%~dp0.','--restart-explorer' -Verb RunAs -Wait`"`r`n`"%~dp0xsvn-daemon.exe`" --background`r`necho 已完成资源管理器 SVN 状态角标注册并重启 Explorer！`r`npause`r`n"
            $uninstallBat = "@echo off`r`nchcp 65001 >nul`r`n`"%~dp0xsvn-daemon.exe`" --uninstall-menu`r`npowershell -NoProfile -ExecutionPolicy Bypass -Command `"Start-Process -FilePath '%~dp0xsvn-daemon.exe' -ArgumentList '--uninstall-overlays','%~dp0.' -Verb RunAs -Wait`"`r`npause`r`n"
            $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
            [System.IO.File]::WriteAllText((Join-Path $stageDir "安装右键菜单.bat"), $installBat, $utf8NoBom)
            [System.IO.File]::WriteAllText((Join-Path $stageDir "启用状态角标(管理员).bat"), $overlayBat, $utf8NoBom)
            [System.IO.File]::WriteAllText((Join-Path $stageDir "卸载右键菜单与角标.bat"), $uninstallBat, $utf8NoBom)

            $zipPath = Join-Path $DistFull "CrossSVN-$rid.zip"
            if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
            Compress-Archive -Path (Join-Path $stageDir "*") -DestinationPath $zipPath -Force
            Write-Host "    已打包便携压缩包: $zipPath" -ForegroundColor Yellow

            if (-not $SkipInstaller) {
                $setupExePath = Join-Path $DistFull "CrossSVN-Setup-$rid.exe"
                Write-Host "    正在封装 Windows 图形化安装程序: $setupExePath ..." -ForegroundColor Cyan

                # Build clean installer payload zip (without manual .bat scripts since Setup handles shortcuts/menus/uninstaller)
                $installerPayloadZip = Join-Path ([System.IO.Path]::GetTempPath()) ("xsvn_payload_" + [guid]::NewGuid().ToString("N") + ".zip")
                try {
                    $payloadItems = Get-ChildItem -LiteralPath $stageDir | Where-Object { $_.Extension -ne ".bat" } | Select-Object -ExpandProperty FullName
                    Compress-Archive -Path $payloadItems -DestinationPath $installerPayloadZip -Force
                    New-WindowsSetupInstaller `
                        -dotnetBin $DotnetBin `
                        -repoRoot $RepoRoot `
                        -configuration $Configuration `
                        -appVersion $AppVersion `
                        -payloadZipPath $installerPayloadZip `
                        -installerOutPath $setupExePath
                } finally {
                    if (Test-Path -LiteralPath $installerPayloadZip) {
                        Remove-Item -Force -LiteralPath $installerPayloadZip -ErrorAction SilentlyContinue
                    }
                }
                Write-Host "    已生成安装程序: $setupExePath" -ForegroundColor Yellow
            }

            if ($useTempBuildStage) {
                try {
                    Sync-DirectoryUnlockSafe -sourceDir $stageDir -destDir $finalStageDir
                } finally {
                    Remove-Item -Recurse -Force -LiteralPath $stageDir -ErrorAction SilentlyContinue
                }
            }
        }
    }

    Write-Host "`n==> [完成] 全部目标平台构建打包完成！输出目录: $DistFull" -ForegroundColor Cyan
}
finally {
    Pop-Location
}
