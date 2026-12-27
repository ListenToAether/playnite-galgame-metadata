#requires -Version 5.1
<#
.SYNOPSIS
    Verifies SettingsView structure for plain and token views (real assertions, non-zero on failure).
.DESCRIPTION
    - Supports -AssemblyDir (defaults to dist\<first plugin Id>) or legacy -Probe.
    - Loads DLLs from bytes to avoid locking files or download-zone LoadFrom issues.
    - Runs in STA (auto-relaunches under powershell -STA if needed).
    - Never calls ShowDialog and never triggers SavePluginSettings (uses 4-arg ctor with save=null).
    - Unwraps ScrollViewer BEFORE touching .Children (fixes original ordering bug).
#>
[CmdletBinding()]
param(
    [string]$AssemblyDir,
    [string]$Probe,
    [string]$PlayniteDir,
    [string]$PlayniteSdk
)

$ErrorActionPreference = 'Stop'

if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') {
    $psExe = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
    if (-not (Test-Path -LiteralPath $psExe -PathType Leaf)) { $psExe = 'powershell.exe' }
    $forward = @('-NoProfile', '-STA', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath)
    if ($AssemblyDir) { $forward += @('-AssemblyDir', $AssemblyDir) }
    if ($Probe)       { $forward += @('-Probe', $Probe) }
    if ($PlayniteDir) { $forward += @('-PlayniteDir', $PlayniteDir) }
    if ($PlayniteSdk) { $forward += @('-PlayniteSdk', $PlayniteSdk) }
    & $psExe @forward
    if ($LASTEXITCODE -ne 0) { throw "test-settings-view.ps1 failed under STA subprocess (exit code $LASTEXITCODE)." }
    return
}

$root = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'common-env.ps1')

Add-Type -AssemblyName PresentationCore
Add-Type -AssemblyName PresentationFramework
Add-Type -AssemblyName WindowsBase
Add-Type -AssemblyName System.Xaml

if ($Probe) {
    if (-not (Test-Path -LiteralPath $Probe -PathType Leaf)) { throw "通过 -Probe 指定的程序集不存在：$Probe" }
    $targetDll = (Resolve-Path -LiteralPath $Probe).ProviderPath
} else {
    $dir = $AssemblyDir
    if ([string]::IsNullOrWhiteSpace($dir)) {
        $firstDef = (Get-GalgamePluginDefinitions)[0]
        $dir = Join-Path $root ('dist\' + $firstDef.Id)
    }
    if (-not (Test-Path -LiteralPath $dir -PathType Container)) {
        throw "程序集目录不存在：$dir。请先运行 tools\build.ps1，或用 -AssemblyDir / -Probe 指定目标 DLL。"
    }
    $dirFull = (Resolve-Path -LiteralPath $dir).ProviderPath
    $yamlPath = Join-Path $dirFull 'extension.yaml'
    $targetDll = $null
    if (Test-Path -LiteralPath $yamlPath -PathType Leaf) {
        $m = Read-GalExtensionManifest $yamlPath
        if ($m -and $m['Module']) {
            $candidate = Join-Path $dirFull $m['Module']
            if (Test-Path -LiteralPath $candidate -PathType Leaf) { $targetDll = (Resolve-Path -LiteralPath $candidate).ProviderPath }
        }
    }
    if (-not $targetDll) {
        $dll = Get-ChildItem -LiteralPath $dirFull -Filter '*.dll' -File -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -ne 'Playnite.SDK.dll' -and $_.Name -notlike '*.resources.dll' } |
            Sort-Object @{ Expression = { if ($_.Name -like '*Metadata.dll') { 0 } else { 1 } } }, Name |
            Select-Object -First 1
        if ($dll) { $targetDll = $dll.FullName }
    }
    if (-not $targetDll) { throw "在目录 $dirFull 中未找到可测试的插件 DLL（已排除 Playnite.SDK.dll）。" }
}

$dir = Split-Path -Parent $targetDll
Write-Host "Testing assembly : $targetDll" -ForegroundColor Cyan

$sdkLocal = Join-Path $dir 'Playnite.SDK.dll'
if (Test-Path -LiteralPath $sdkLocal -PathType Leaf) { $sdkPath = (Resolve-Path -LiteralPath $sdkLocal).ProviderPath }
else { $sdkPath = Get-PlayniteSdkPath -PlayniteDir $PlayniteDir -PlayniteSdk $PlayniteSdk -ProjectRoot $root }

$sdkAsm = [Reflection.Assembly]::Load([System.IO.File]::ReadAllBytes($sdkPath))
$asmCache = @{ 'Playnite.SDK' = $sdkAsm }
$resolveHandler = [System.ResolveEventHandler]{
    param($sender, $eventArgs)
    $reqName = (New-Object System.Reflection.AssemblyName($eventArgs.Name)).Name
    if ($asmCache.ContainsKey($reqName)) { return $asmCache[$reqName] }
    $candidate = Join-Path $dir ($reqName + '.dll')
    if (Test-Path -LiteralPath $candidate -PathType Leaf) {
        try {
            $loaded = [Reflection.Assembly]::Load([System.IO.File]::ReadAllBytes($candidate))
            $asmCache[$reqName] = $loaded
            return $loaded
        } catch { return $null }
    }
    return $null
}.GetNewClosure()
[AppDomain]::CurrentDomain.add_AssemblyResolve($resolveHandler)

function Unwrap-ToPanel($Content) {
    $cur = $Content
    while ($null -ne $cur -and -not ($cur -is [System.Windows.Controls.Panel])) {
        if ($cur -is [System.Windows.Controls.ContentControl]) {
            $cur = $cur.Content
        } elseif ($cur -is [System.Windows.Controls.Decorator]) {
            $cur = $cur.Child
        } else {
            break
        }
    }
    return $cur
}

function Get-DescendantsOfType($Root, [Type]$FilterType) {
    $list = New-Object System.Collections.Generic.List[object]
    $queue = New-Object System.Collections.Queue
    $queue.Enqueue($Root)
    while ($queue.Count -gt 0) {
        $node = $queue.Dequeue()
        if ($null -eq $node) { continue }
        if ($FilterType.IsInstanceOfType($node)) { $list.Add($node) }
        if ($node -is [System.Windows.Controls.Panel]) {
            foreach ($child in $node.Children) { $queue.Enqueue($child) }
        } elseif ($node -is [System.Windows.Controls.ContentControl]) {
            if ($null -ne $node.Content -and -not ($node -is [System.Windows.Controls.CheckBox]) -and -not ($node -is [System.Windows.Controls.ComboBox])) {
                $queue.Enqueue($node.Content)
            }
        } elseif ($node -is [System.Windows.Controls.Decorator]) {
            if ($null -ne $node.Child) { $queue.Enqueue($node.Child) }
        }
    }
    return $list.ToArray()
}

try {
    $asm = [Reflection.Assembly]::Load([System.IO.File]::ReadAllBytes($targetDll))

    $settingsType = $asm.GetType('GalgameMetadata.Playnite.PluginSettings')
    $viewType = $asm.GetType('GalgameMetadata.Playnite.SettingsView')
    if ($null -eq $settingsType -or $null -eq $viewType) {
        throw "在程序集 $targetDll 中未找到 GalgameMetadata.Playnite.PluginSettings 或 SettingsView 类型。"
    }

    $settings = [Activator]::CreateInstance($settingsType)

    # Plain view (Ymgal style) and token view (TouchGAL style), created the same way Playnite does it.
    $plain = [Activator]::CreateInstance($viewType, [object[]]@($settings, 'Ymgal', 'https://www.ymgal.games/', $false))
    $token = [Activator]::CreateInstance($viewType, [object[]]@($settings, 'TouchGAL', 'https://www.touchgal.ink/', $true))

    if ($null -eq $plain -or $null -eq $plain.Content) { throw '普通设置视图 Content 为空。' }
    if ($null -eq $token -or $null -eq $token.Content) { throw '令牌设置视图 Content 为空。' }

    "plain view content: " + ($null -ne $plain.Content)
    "token view content: " + ($null -ne $token.Content)

    # Unwrap ScrollViewer (and any intermediate ContentControl/Decorator) BEFORE accessing .Children.
    $plainPanel = Unwrap-ToPanel $plain.Content
    $tokenPanel = Unwrap-ToPanel $token.Content

    if ($null -eq $plainPanel -or -not ($plainPanel -is [System.Windows.Controls.Panel])) {
        throw "普通设置视图解包后不是 Panel（实际类型：$(if ($plainPanel) { $plainPanel.GetType().FullName } else { 'null' })）。"
    }
    if ($null -eq $tokenPanel -or -not ($tokenPanel -is [System.Windows.Controls.Panel])) {
        throw "令牌设置视图解包后不是 Panel（实际类型：$(if ($tokenPanel) { $tokenPanel.GetType().FullName } else { 'null' })）。"
    }

    "plain panel children: " + $plainPanel.Children.Count
    "token panel children: " + $tokenPanel.Children.Count

    if ($plainPanel.Children.Count -le 0) { throw '普通设置视图 Panel.Children 为空！' }
    if ($tokenPanel.Children.Count -le 0) { throw '令牌设置视图 Panel.Children 为空！' }
    if ($tokenPanel.Children.Count -le $plainPanel.Children.Count) {
        throw ("令牌设置视图的控件数（{0}）应严格多于普通视图（{1}），实际未增多！" -f $tokenPanel.Children.Count, $plainPanel.Children.Count)
    }

    # Token input may be a TextBox or PasswordBox depending on plugin version; count input controls.
    $plainBoxes = @(Get-DescendantsOfType $plainPanel ([System.Windows.Controls.TextBox])) + @(Get-DescendantsOfType $plainPanel ([System.Windows.Controls.PasswordBox]))
    $tokenBoxes = @(Get-DescendantsOfType $tokenPanel ([System.Windows.Controls.TextBox])) + @(Get-DescendantsOfType $tokenPanel ([System.Windows.Controls.PasswordBox]))
    if ($plainBoxes.Count -lt 1) { throw '普通设置视图应至少包含最大标签数输入框（TextBox/PasswordBox），实际未找到。' }
    if ($tokenBoxes.Count -le $plainBoxes.Count) {
        throw ("令牌设置视图应包含比普通视图更多的输入框（API 令牌输入框），普通={0}，令牌={1}。" -f $plainBoxes.Count, $tokenBoxes.Count)
    }

    $tokenTextBlocks = @(Get-DescendantsOfType $tokenPanel ([System.Windows.Controls.TextBlock]))
    if ($tokenTextBlocks.Count -eq 0) { throw '令牌设置视图中没有任何 TextBlock 标签。' }
    $texts = New-Object System.Collections.Generic.List[string]
    foreach ($tb in $tokenTextBlocks) {
        if ([string]::IsNullOrWhiteSpace($tb.Text)) { throw '令牌设置视图中存在文本为空的 TextBlock！' }
        $texts.Add($tb.Text)
    }

    $apiLabels = @($texts | Where-Object { $_.Contains('TouchGAL') -and $_.Contains('API') })
    if ($apiLabels.Count -eq 0) { throw '令牌设置视图中未找到 TouchGAL API 令牌相关的关键标签。' }

    "token view labels: " + ($texts -join ' / ')
    "OK"
}
finally {
    [AppDomain]::CurrentDomain.remove_AssemblyResolve($resolveHandler)
}
