<#
.SYNOPSIS
    一键编译并打包 CrossSVN Windows 平台独立发行包与原生安装程序（免安装 .NET 运行时）。
    支持目标：win-x64。

    默认同时输出免安装便携归档与原生安装程序（可通过 -SkipInstaller 仅打便携包）：
      • Windows (win-x64) : CrossSVN-Setup-win-x64.exe (单文件图形向导安装包) + CrossSVN-win-x64.zip

.EXAMPLE
    # Windows 上一键编译并生成便携包 + 安装程序
    powershell -ExecutionPolicy Bypass -File .\scripts\publish-windows.ps1

    # 仅打包免安装便携压缩包
    powershell -ExecutionPolicy Bypass -File .\scripts\publish-windows.ps1 -SkipInstaller
#>
param(
    [string[]]$Targets = @("win-x64"),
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

                $clOut = & "$msvcBin\cl.exe" /nologo /c /O2 /utf-8 /GS- /Gs1048576 /Zl /EHs-c- /GR- "$extDir\CrossSvnShellExt.cpp" "/Fo$impTemp\CrossSvnShellExt.obj" 2>&1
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

    Write-Host "==> [0] 使用 .NET SDK: $DotnetSdkVerText ($DotnetBin)" -ForegroundColor Cyan

    $ResolvedTargets = $Targets | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne "" }

    foreach ($rid in $ResolvedTargets) {
        if (-not $rid.StartsWith("win-")) {
            throw "publish-windows.ps1 仅支持 Windows 目标 (win-*)，收到不支持的目标: $rid"
        }

        Write-Host "`n==> [构建 $rid] 正在交叉编译自包含发行包..." -ForegroundColor Green
        $finalStageDir = Join-Path $DistFull $rid
        $useTempBuildStage = $false
        $stageDir = $finalStageDir

        if ($IsWinHost) {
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
        $uninstallBat = "@echo off`r`nchcp 65001 >nul`r`n`"%~dp0xsvn-daemon.exe`" --uninstall-menu`r`npowershell -NoProfile -ExecutionPolicy Bypass -Command `"Start-Process -FilePath '%~dp0xsvn-daemon.exe' -ArgumentList '--uninstall-overlays','%~dp0.','--restart-explorer' -Verb RunAs -Wait`"`r`npause`r`n"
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

    Write-Host "`n==> [完成] Windows 目标平台构建打包完成！输出目录: $DistFull" -ForegroundColor Cyan
}
finally {
    Pop-Location
}
