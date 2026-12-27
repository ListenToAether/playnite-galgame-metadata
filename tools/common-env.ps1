#requires -Version 5.1
# Common environment detection helpers shared by build, pack, install and test scripts.
# This file is meant to be dot-sourced: . (Join-Path $PSScriptRoot 'common-env.ps1')
# It only defines functions and script-scope constants; dot-sourcing it has no side effects.

$script:GalCommonToolsDir = $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($script:GalCommonToolsDir)) {
    $script:GalCommonToolsDir = Split-Path -Parent $MyInvocation.MyCommand.Path
}
$script:GalCommonProjectRoot = Split-Path -Parent $script:GalCommonToolsDir

# ---------------------------------------------------------------------------
# Native process invocation without PowerShell 5.1 NativeCommandError issues.
# Uses UTF-8 decoding for stdout/stderr (pair with csc /utf8output).
# ---------------------------------------------------------------------------
function ConvertTo-GalProcessArgument {
    param([AllowEmptyString()][string]$Argument)
    if ($null -eq $Argument) { return '""' }
    if ($Argument.Length -gt 0 -and $Argument -notmatch '[\s"]') { return $Argument }

    $sb = New-Object System.Text.StringBuilder
    [void]$sb.Append('"')
    $slashes = 0
    foreach ($ch in $Argument.ToCharArray()) {
        if ($ch -eq '\') {
            $slashes++
        }
        elseif ($ch -eq '"') {
            [void]$sb.Append(('\' * ($slashes * 2 + 1)))
            [void]$sb.Append('"')
            $slashes = 0
        }
        else {
            if ($slashes -gt 0) { [void]$sb.Append(('\' * $slashes)); $slashes = 0 }
            [void]$sb.Append($ch)
        }
    }
    if ($slashes -gt 0) { [void]$sb.Append(('\' * ($slashes * 2))) }
    [void]$sb.Append('"')
    return $sb.ToString()
}

function ConvertTo-GalCommandLine {
    param([string[]]$Arguments)
    if (-not $Arguments -or $Arguments.Count -eq 0) { return '' }
    $parts = foreach ($a in $Arguments) { ConvertTo-GalProcessArgument $a }
    return ($parts -join ' ')
}

function Invoke-GalNative {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [string[]]$Arguments = @(),
        [string]$WorkingDirectory,
        [int]$TimeoutSec = 300
    )
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $FilePath
    $psi.Arguments = ConvertTo-GalCommandLine $Arguments
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
    $psi.StandardErrorEncoding = [System.Text.Encoding]::UTF8
    if ($WorkingDirectory) { $psi.WorkingDirectory = $WorkingDirectory }

    $proc = New-Object System.Diagnostics.Process
    $proc.StartInfo = $psi
    try {
        [void]$proc.Start()
        $outTask = $proc.StandardOutput.ReadToEndAsync()
        $errTask = $proc.StandardError.ReadToEndAsync()
        $finished = $proc.WaitForExit([Math]::Max(1, $TimeoutSec) * 1000)
        if (-not $finished) {
            try { $proc.Kill() } catch { }
            throw "Process timed out after $TimeoutSec seconds: $FilePath"
        }
        $proc.WaitForExit()
        $stdOut = $outTask.GetAwaiter().GetResult()
        $stdErr = $errTask.GetAwaiter().GetResult()
        return [PSCustomObject]@{
            ExitCode = $proc.ExitCode
            StdOut   = $stdOut
            StdErr   = $stdErr
            Output   = (($stdOut, $stdErr | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }) -join [Environment]::NewLine).Trim()
        }
    }
    finally {
        $proc.Dispose()
    }
}

# ---------------------------------------------------------------------------
# Plugin definitions (single source of truth for build / pack / install).
# ---------------------------------------------------------------------------
function Get-GalgamePluginDefinitions {
    $raw = @(
        @{ Folder = 'Ymgal';      Assembly = 'YmgalMetadata';      Guid = '2460c7c5-5f79-4ebe-826d-cba2084e2464'; Name = 'Ymgal Metadata Provider';      Url = 'https://www.ymgal.games/';      Color = '#E4572E'; Letters = 'YM' },
        @{ Folder = 'Kungal';     Assembly = 'KungalMetadata';     Guid = '664139ab-88b1-4be5-869e-592b81e21df6'; Name = 'Kungal Metadata Provider';     Url = 'https://www.kungal.com/';       Color = '#2E86AB'; Letters = 'KG' },
        @{ Folder = 'Hikarinagi'; Assembly = 'HikarinagiMetadata'; Guid = '57db3d17-7ad1-4f98-83b3-bcffb08ef8d2'; Name = 'Hikarinagi Metadata Provider'; Url = 'https://www.hikarinagi.org/';    Color = '#F4A261'; Letters = 'HK' },
        @{ Folder = 'Shionlib';   Assembly = 'ShionlibMetadata';   Guid = 'e882fba8-217a-4fcd-a400-b53b3392a734'; Name = 'Shionlib Metadata Provider';   Url = 'https://shionlib.com/zh';        Color = '#6A4C93'; Letters = 'SL' },
        @{ Folder = 'Touchgal';   Assembly = 'TouchgalMetadata';   Guid = 'af145bc3-1883-4933-a1d7-d5124de2cccd'; Name = 'TouchGAL Metadata Provider';   Url = 'https://www.touchgal.com/';      Color = '#2A9D8F'; Letters = 'TG' }
    )
    return @($raw | ForEach-Object {
        $folderId = "$($_.Assembly)_$($_.Guid)"
        [PSCustomObject]@{
            Folder  = $_.Folder
            Assembly = $_.Assembly
            Module  = "$($_.Assembly).dll"
            Id      = $folderId
            Guid    = $_.Guid
            Name    = $_.Name
            Author  = 'galgame-metadata'
            Type    = 'MetadataProvider'
            Icon    = 'icon.png'
            Url     = $_.Url
            Color   = $_.Color
            Letters = $_.Letters
        }
    })
}

# Reads simple top-level scalar fields from extension.yaml without external YAML modules.
function Read-GalExtensionManifest {
    param([Parameter(Mandatory = $true)][string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) { return $null }
    $result = @{}
    foreach ($line in [System.IO.File]::ReadAllLines($Path)) {
        if ($line -match '^\s*([A-Za-z][A-Za-z0-9_-]*)\s*:\s*(.*?)\s*$') {
            $key = $Matches[1]
            $val = $Matches[2]
            if (-not $result.ContainsKey($key)) { $result[$key] = $val }
        }
    }
    return $result
}

function ConvertTo-GalAssemblyVersion {
    param([Parameter(Mandatory = $true)][string]$Version)
    if ([string]::IsNullOrWhiteSpace($Version)) { throw 'Version cannot be empty.' }
    $clean = $Version.Trim() -replace '^[vV]', ''
    $parts = $clean.Split('.')
    if ($parts.Count -gt 4) { throw "Invalid version '$Version': at most 4 numeric segments are allowed." }
    $numbers = @()
    foreach ($p in $parts) {
        $n = 0
        if (-not [int]::TryParse($p, [ref]$n) -or $n -lt 0 -or $n -gt 65534) {
            throw "Invalid version '$Version': each segment must be an integer between 0 and 65534."
        }
        $numbers += $n
    }
    while ($numbers.Count -lt 4) { $numbers += 0 }
    return ($numbers -join '.')
}

# ---------------------------------------------------------------------------
# Playnite installation discovery.
# Returns an object with InstallDir, DesktopExe, FullscreenExe, PlayniteSdk, Found.
# When not found, returns Found = $false with null path fields (never throws).
# ---------------------------------------------------------------------------
function Resolve-PlayniteCandidateDirectory {
    param([string]$Candidate)
    if ([string]::IsNullOrWhiteSpace($Candidate)) { return $null }
    $c = $Candidate.Trim().Trim('"').Trim("'")
    if ($c -match ',\s*-?\d+$') { $c = ($c -replace ',\s*-?\d+$', '').Trim() }
    if ([string]::IsNullOrWhiteSpace($c)) { return $null }
    if ($c -like '*.exe' -or (Test-Path -LiteralPath $c -PathType Leaf -ErrorAction SilentlyContinue)) {
        $parent = Split-Path -Parent $c
        if ($parent) { $c = $parent }
    }
    return $c
}

function Get-PlayniteInstallInfo {
    [CmdletBinding()]
    param(
        [string]$PlayniteDir,
        [string]$PlaynitePath
    )

    $foundDir = $null

    # Priority 1: explicit parameters.
    foreach ($explicit in @($PlaynitePath, $PlayniteDir)) {
        if ([string]::IsNullOrWhiteSpace($explicit)) { continue }
        $dir = Resolve-PlayniteCandidateDirectory $explicit
        if ($dir -and (Test-Path -LiteralPath (Join-Path $dir 'Playnite.DesktopApp.exe') -ErrorAction SilentlyContinue)) {
            $foundDir = (Resolve-Path -LiteralPath $dir).ProviderPath
            break
        }
    }

    # Priority 2: currently running Playnite processes.
    if (-not $foundDir) {
        $procs = @(Get-Process -Name 'Playnite.DesktopApp', 'Playnite.FullscreenApp' -ErrorAction SilentlyContinue | Where-Object { $_.Path })
        $ordered = @($procs | Where-Object { $_.ProcessName -eq 'Playnite.DesktopApp' }) + @($procs | Where-Object { $_.ProcessName -ne 'Playnite.DesktopApp' })
        foreach ($p in $ordered) {
            $dir = Split-Path -Parent $p.Path
            if ($dir -and (Test-Path -LiteralPath (Join-Path $dir 'Playnite.DesktopApp.exe') -ErrorAction SilentlyContinue)) {
                $foundDir = (Resolve-Path -LiteralPath $dir).ProviderPath
                break
            }
        }
    }

    # Priority 3: Windows uninstall registry entries (validate InstallLocation really contains Playnite).
    if (-not $foundDir) {
        $regPaths = @(
            'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*',
            'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*',
            'HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*'
        )
        $items = @(Get-ItemProperty -Path $regPaths -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -like 'Playnite*' })
        foreach ($item in $items) {
            foreach ($candidate in @($item.InstallLocation, $item.DisplayIcon)) {
                $dir = Resolve-PlayniteCandidateDirectory $candidate
                if ($dir -and (Test-Path -LiteralPath (Join-Path $dir 'Playnite.DesktopApp.exe') -ErrorAction SilentlyContinue)) {
                    $foundDir = (Resolve-Path -LiteralPath $dir).ProviderPath
                    break
                }
            }
            if ($foundDir) { break }
        }
    }

    # Priority 4: well-known default locations (NOT %APPDATA%\Playnite, which is user data).
    if (-not $foundDir) {
        $defaults = @(
            (Join-Path $env:LOCALAPPDATA 'Playnite'),
            (Join-Path $env:ProgramFiles 'Playnite'),
            $(if (${env:ProgramFiles(x86)}) { Join-Path ${env:ProgramFiles(x86)} 'Playnite' } else { $null }),
            'D:\Playnite',
            'C:\Playnite'
        )
        foreach ($candidate in $defaults) {
            if ([string]::IsNullOrWhiteSpace($candidate)) { continue }
            if (Test-Path -LiteralPath (Join-Path $candidate 'Playnite.DesktopApp.exe') -ErrorAction SilentlyContinue) {
                $foundDir = (Resolve-Path -LiteralPath $candidate).ProviderPath
                break
            }
        }
    }

    if (-not $foundDir) {
        return [PSCustomObject]@{
            InstallDir    = $null
            DesktopExe    = $null
            FullscreenExe = $null
            PlayniteSdk   = $null
            Found         = $false
        }
    }

    $desktopExe = Join-Path $foundDir 'Playnite.DesktopApp.exe'
    $fullscreenExe = Join-Path $foundDir 'Playnite.FullscreenApp.exe'
    $sdkPath = Join-Path $foundDir 'Playnite.SDK.dll'

    return [PSCustomObject]@{
        InstallDir    = $foundDir
        DesktopExe    = $desktopExe
        FullscreenExe = $fullscreenExe
        PlayniteSdk   = $(if (Test-Path -LiteralPath $sdkPath) { $sdkPath } else { $null })
        Found         = $true
    }
}

function Get-PlayniteSdkPath {
    [CmdletBinding()]
    param(
        [string]$PlayniteSdk,
        [string]$PlayniteDir,
        [string]$PlaynitePath,
        [string]$ProjectRoot
    )
    if (-not $ProjectRoot) { $ProjectRoot = $script:GalCommonProjectRoot }

    if (-not [string]::IsNullOrWhiteSpace($PlayniteSdk)) {
        if (Test-Path -LiteralPath $PlayniteSdk -PathType Leaf) {
            return (Resolve-Path -LiteralPath $PlayniteSdk).ProviderPath
        }
        throw "通过 -PlayniteSdk 指定的 Playnite.SDK.dll 不存在：$PlayniteSdk。请检查路径拼写，或去掉该参数让脚本自动探测。"
    }

    if (-not [string]::IsNullOrWhiteSpace($PlayniteDir)) {
        $explicitDir = Resolve-PlayniteCandidateDirectory $PlayniteDir
        if ($explicitDir) {
            $explicitSdk = Join-Path $explicitDir 'Playnite.SDK.dll'
            if (Test-Path -LiteralPath $explicitSdk -PathType Leaf) {
                return (Resolve-Path -LiteralPath $explicitSdk).ProviderPath
            }
        }
    }

    $info = Get-PlayniteInstallInfo -PlayniteDir $PlayniteDir -PlaynitePath $PlaynitePath
    if ($info -and $info.Found -and $info.PlayniteSdk -and (Test-Path -LiteralPath $info.PlayniteSdk -PathType Leaf)) {
        return $info.PlayniteSdk
    }

    $bundled = Join-Path $ProjectRoot 'tools\probe\Playnite.SDK.dll'
    if (Test-Path -LiteralPath $bundled -PathType Leaf) {
        return (Resolve-Path -LiteralPath $bundled).ProviderPath
    }

    if ($env:APPDATA) {
        $extRoot = Join-Path $env:APPDATA 'Playnite\Extensions'
        if (Test-Path -LiteralPath $extRoot -PathType Container) {
            $other = Get-ChildItem -LiteralPath $extRoot -Filter 'Playnite.SDK.dll' -Recurse -File -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($other) { return $other.FullName }
        }
    }

    throw ("未能找到 Playnite.SDK.dll（已依次检查 -PlayniteSdk 参数、Playnite 安装目录、项目内置 tools\probe\Playnite.SDK.dll 以及本地扩展目录）。`n" +
           "请通过以下任一方式指定：`n" +
           "  1. -PlayniteDir 'D:\Playnite'   （指定 Playnite 安装目录，目录下需含 Playnite.SDK.dll）`n" +
           "  2. -PlayniteSdk 'C:\path\Playnite.SDK.dll'   （直接指定 SDK DLL 完整路径）`n" +
           "  3. 将 Playnite.SDK.dll 复制到项目的 tools\probe\ 目录下作为离线编译引用。")
}

# ---------------------------------------------------------------------------
# C# compiler discovery.
# Kind = 'Roslyn' | 'Framework'
# SupportsLangVersion / LangVersion = value to pass after /langversion: ('7.3' or '5').
# ArgumentsPrefix = extra leading arguments before csc flags (empty for csc.exe).
# ---------------------------------------------------------------------------
function Get-CSharpCompiler {
    [CmdletBinding()]
    param(
        [string]$CscPath,
        [string]$ProjectRoot
    )
    if (-not $ProjectRoot) { $ProjectRoot = $script:GalCommonProjectRoot }

    function New-CompilerResult([string]$exePath, [string]$kind) {
        $lang = if ($kind -eq 'Roslyn') { '7.3' } else { '5' }
        return [PSCustomObject]@{
            Kind                = $kind
            ExePath             = $exePath
            ArgumentsPrefix     = @()
            SupportsLangVersion = $lang
            LangVersion         = $lang
            IsRoslyn            = ($kind -eq 'Roslyn')
        }
    }

    if (-not [string]::IsNullOrWhiteSpace($CscPath)) {
        if (-not (Test-Path -LiteralPath $CscPath -PathType Leaf)) {
            throw "通过 -CscPath 指定的 C# 编译器不存在：$CscPath"
        }
        $full = (Resolve-Path -LiteralPath $CscPath).ProviderPath
        $kind = 'Roslyn'
        if ($full -match '\\Microsoft\.NET\\Framework(64)?\\v[0-9.]+\\csc\.exe$') { $kind = 'Framework' }
        return (New-CompilerResult $full $kind)
    }

    # 2. Local / compatible Roslyn locations.
    $localCandidates = @(
        (Join-Path $env:TEMP 'galtool\x\roslyn2\tasks\net472\csc.exe'),
        $env:GALGAME_ROSLYN_CSC,
        (Join-Path $ProjectRoot '.tools\roslyn\tasks\net472\csc.exe')
    )
    foreach ($candidate in $localCandidates) {
        if ([string]::IsNullOrWhiteSpace($candidate)) { continue }
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            return (New-CompilerResult (Resolve-Path -LiteralPath $candidate).ProviderPath 'Roslyn')
        }
    }

    # 3. Visual Studio / Build Tools Roslyn via vswhere, then bounded directory search.
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path -LiteralPath $vswhere -PathType Leaf) {
        try {
            $vsResult = Invoke-GalNative -FilePath $vswhere -Arguments @('-latest', '-products', '*', '-find', 'MSBuild\**\Roslyn\csc.exe') -TimeoutSec 30
            if ($vsResult.ExitCode -eq 0 -and $vsResult.StdOut) {
                $lines = $vsResult.StdOut -split "`r?`n" | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
                foreach ($line in $lines) {
                    $p = $line.Trim()
                    if (Test-Path -LiteralPath $p -PathType Leaf) {
                        return (New-CompilerResult (Resolve-Path -LiteralPath $p).ProviderPath 'Roslyn')
                    }
                }
            }
        } catch { }
    }

    $vsRoots = @()
    foreach ($pf in @($env:ProgramFiles, ${env:ProgramFiles(x86)})) {
        if ($pf) {
            $candidateRoot = Join-Path $pf 'Microsoft Visual Studio'
            if (Test-Path -LiteralPath $candidateRoot -PathType Container) { $vsRoots += $candidateRoot }
        }
    }
    if ($vsRoots.Count -gt 0) {
        $foundRoslyn = $null
        foreach ($vsRoot in $vsRoots) {
            $children = $null
            try {
                $children = @(Get-ChildItem -LiteralPath $vsRoot -Filter 'csc.exe' -Recurse -Depth 6 -File -ErrorAction SilentlyContinue)
            } catch {
                $children = @(Get-ChildItem -LiteralPath $vsRoot -Filter 'csc.exe' -Recurse -File -ErrorAction SilentlyContinue | Where-Object { ($_.FullName.Split('\').Count - $vsRoot.Split('\').Count) -le 8 })
            }
            $preferred = @($children | Where-Object { $_.FullName -match '\\MSBuild\\(Current|15\.0|[0-9.]+)\\Bin\\Roslyn\\csc\.exe$' })
            if (-not $preferred -or $preferred.Count -eq 0) {
                $preferred = @($children | Where-Object { $_.FullName -match '\\Roslyn\\csc\.exe$' })
            }
            if ($preferred -and $preferred.Count -gt 0) {
                $foundRoslyn = ($preferred | Sort-Object FullName | Select-Object -First 1).FullName
                break
            }
        }
        if ($foundRoslyn) { return (New-CompilerResult $foundRoslyn 'Roslyn') }
    }

    # 4. .NET SDK Roslyn (gracefully skipped when dotnet runtime has no SDK installed).
    $dotnetCmd = Get-Command 'dotnet.exe' -ErrorAction SilentlyContinue
    if (-not $dotnetCmd) { $dotnetCmd = Get-Command 'dotnet' -ErrorAction SilentlyContinue }
    if ($dotnetCmd) {
        try {
            $sdkList = Invoke-GalNative -FilePath $dotnetCmd.Source -Arguments @('--list-sdks') -TimeoutSec 30
            if ($sdkList.ExitCode -eq 0 -and -not [string]::IsNullOrWhiteSpace($sdkList.StdOut)) {
                $dotnetRoot = Split-Path -Parent $dotnetCmd.Source
                $sdkDir = Join-Path $dotnetRoot 'sdk'
                if (Test-Path -LiteralPath $sdkDir -PathType Container) {
                    $versions = @(Get-ChildItem -LiteralPath $sdkDir -Directory -ErrorAction SilentlyContinue | Sort-Object {
                        $v = $null
                        if ([version]::TryParse($_.Name, [ref]$v)) { $v } else { [version]'0.0.0.0' }
                    } -Descending)
                    foreach ($verDir in $versions) {
                        $cscCandidate = Join-Path $verDir.FullName 'Roslyn\bincore\csc.exe'
                        if (Test-Path -LiteralPath $cscCandidate -PathType Leaf) {
                            return (New-CompilerResult $cscCandidate 'Roslyn')
                        }
                    }
                }
            }
        } catch { }
    }

    # 5. Reliable fallback: inbox .NET Framework C# compiler (C# 5).
    $fwCandidates = @(
        (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'),
        (Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe')
    )
    foreach ($candidate in $fwCandidates) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            return (New-CompilerResult (Resolve-Path -LiteralPath $candidate).ProviderPath 'Framework')
        }
    }

    throw '未找到可用的 C# 编译器（已检查 -CscPath、Roslyn、Visual Studio、dotnet SDK 和 Windows 自带的 .NET Framework csc.exe）。请通过 -CscPath 显式指定 csc.exe 路径。'
}

# ---------------------------------------------------------------------------
# .NET Framework reference assemblies for compilation (no SDK required).
# ---------------------------------------------------------------------------
function Get-FrameworkReferences {
    [CmdletBinding()]
    param(
        [string]$ReferenceDir
    )

    $refDir = $null
    if (-not [string]::IsNullOrWhiteSpace($ReferenceDir)) {
        if (-not (Test-Path -LiteralPath $ReferenceDir -PathType Container)) {
            throw "指定的引用程序集目录不存在：$ReferenceDir"
        }
        $refDir = (Resolve-Path -LiteralPath $ReferenceDir).ProviderPath
    } else {
        $nugetStyleDir = if (${env:ProgramFiles(x86)}) { Join-Path ${env:ProgramFiles(x86)} 'Reference Assemblies\Microsoft\Framework\.NETFramework\v4.6.2' } else { 'C:\Program Files (x86)\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.6.2' }
        if (Test-Path -LiteralPath (Join-Path $nugetStyleDir 'mscorlib.dll') -PathType Leaf) {
            $refDir = $nugetStyleDir
        } else {
            $fwDir = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
            if (-not (Test-Path -LiteralPath $fwDir -PathType Container)) {
                $fwDir = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319'
            }
            if (-not (Test-Path -LiteralPath $fwDir -PathType Container)) {
                throw "未找到 .NET Framework 运行库引用目录：$fwDir。可通过 -ReferenceDir 手动指定。"
            }
            $refDir = $fwDir
        }
    }

    $requiredNames = @(
        'mscorlib.dll',
        'System.dll',
        'System.Core.dll',
        'System.Net.Http.dll',
        'System.Xml.dll',
        'System.Xml.Linq.dll',
        'System.Runtime.Serialization.dll',
        'System.Xaml.dll',
        'System.Drawing.dll',
        'PresentationCore.dll',
        'PresentationFramework.dll',
        'WindowsBase.dll'
    )

    $refs = New-Object System.Collections.ArrayList
    foreach ($name in $requiredNames) {
        $candidates = @(
            (Join-Path $refDir $name),
            (Join-Path $refDir "WPF\$name")
        )
        $hit = $null
        foreach ($c in $candidates) {
            if (Test-Path -LiteralPath $c -PathType Leaf) { $hit = $c; break }
        }
        if ($hit) {
            [void]$refs.Add($hit)
        } elseif ($name -in @('mscorlib.dll', 'System.dll', 'System.Core.dll', 'PresentationCore.dll', 'PresentationFramework.dll', 'WindowsBase.dll')) {
            throw "引用程序集目录中缺少必需组件 $name ：$refDir"
        }
    }

    $facadesDir = Join-Path $refDir 'Facades'
    if (Test-Path -LiteralPath $facadesDir -PathType Container) {
        foreach ($facadeName in @('System.Runtime.dll')) {
            $facadePath = Join-Path $facadesDir $facadeName
            if (Test-Path -LiteralPath $facadePath -PathType Leaf) { [void]$refs.Add($facadePath) }
        }
    }

    return $refs.ToArray()
}
