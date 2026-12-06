<#
.SYNOPSIS
    一键交叉编译并打包 CrossSVN 全平台独立发行包与原生安装程序（免安装 .NET 运行时，兼容 Windows / macOS / Linux）。
    内部按目标平台自动调用独立打包脚本：
      • Windows : .\scripts\publish-windows.ps1 (win-x64)
      • macOS   : .\scripts\publish-macos.ps1   (osx-arm64, osx-x64)
      • Linux   : .\scripts\publish-linux.ps1   (linux-x64)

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

$ResolvedTargets = @($Targets | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne "" })
if ($ResolvedTargets.Count -eq 0) {
    throw "未指定任何有效的目标平台 (Targets)。"
}

$winTargets   = @($ResolvedTargets | Where-Object { $_.StartsWith("win-") })
$macTargets   = @($ResolvedTargets | Where-Object { $_.StartsWith("osx-") })
$linuxTargets = @($ResolvedTargets | Where-Object { $_.StartsWith("linux-") })
$unknownTargets = @($ResolvedTargets | Where-Object { -not ($_.StartsWith("win-") -or $_.StartsWith("osx-") -or $_.StartsWith("linux-")) })

if ($unknownTargets.Count -gt 0) {
    throw "不支持的目标平台: $($unknownTargets -join ', ')"
}

if ($winTargets.Count -gt 0) {
    & (Join-Path $PSScriptRoot "publish-windows.ps1") -Targets $winTargets -Configuration $Configuration -OutputRoot $OutputRoot -SkipInstaller:$SkipInstaller
}

if ($macTargets.Count -gt 0) {
    & (Join-Path $PSScriptRoot "publish-macos.ps1") -Targets $macTargets -Configuration $Configuration -OutputRoot $OutputRoot -SkipInstaller:$SkipInstaller
}

if ($linuxTargets.Count -gt 0) {
    & (Join-Path $PSScriptRoot "publish-linux.ps1") -Targets $linuxTargets -Configuration $Configuration -OutputRoot $OutputRoot -SkipInstaller:$SkipInstaller
}

$RepoRoot = Split-Path -Parent $PSScriptRoot
$DistFull = if ([System.IO.Path]::IsPathRooted($OutputRoot)) {
    [System.IO.Path]::GetFullPath($OutputRoot)
} else {
    Join-Path $RepoRoot $OutputRoot
}

Write-Host "`n==> [完成] 全部目标平台构建打包完成！输出目录: $DistFull" -ForegroundColor Cyan
