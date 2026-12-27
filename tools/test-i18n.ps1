#requires -Version 5.1
<#
.SYNOPSIS
    Renders SettingsView in Chinese and English and asserts real UI language switching.
.DESCRIPTION
    - Loads the plugin DLL (or -Probe target) and Playnite.SDK.dll from bytes (no file locks).
    - Runs in STA (auto-relaunches under powershell -STA when invoked from MTA).
    - Uses 4-arg SettingsView constructor (save callback = null), so SavePluginSettings is NEVER called
      and no settings files are written to the user's Playnite profile.
    - Writes i18n.txt only to -OutFile (defaults to $env:TEMP\galgame-metadata-tests\i18n.txt, never dist).
    - Exits non-zero (throws) if any key label is empty or switching language does not change text.
#>
[CmdletBinding()]
param(
    [string]$AssemblyDir,
    [string]$Probe,
    [string]$OutFile = (Join-Path $env:TEMP 'galgame-metadata-tests\i18n.txt'),
    [string]$PlayniteDir,
    [string]$PlayniteSdk
)

$ErrorActionPreference = 'Stop'

# Ensure STA for WPF UserControl instantiation.
if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') {
    $psExe = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
    if (-not (Test-Path -LiteralPath $psExe -PathType Leaf)) { $psExe = 'powershell.exe' }
    $forward = @('-NoProfile', '-STA', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath, '-OutFile', $OutFile)
    if ($AssemblyDir) { $forward += @('-AssemblyDir', $AssemblyDir) }
    if ($Probe)       { $forward += @('-Probe', $Probe) }
    if ($PlayniteDir) { $forward += @('-PlayniteDir', $PlayniteDir) }
    if ($PlayniteSdk) { $forward += @('-PlayniteSdk', $PlayniteSdk) }
    & $psExe @forward
    if ($LASTEXITCODE -ne 0) { throw "test-i18n.ps1 failed under STA subprocess (exit code $LASTEXITCODE)." }
    return
}

$root = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'common-env.ps1')

Add-Type -AssemblyName PresentationCore
Add-Type -AssemblyName PresentationFramework
Add-Type -AssemblyName WindowsBase
Add-Type -AssemblyName System.Xaml

function Resolve-TargetDll {
    if ($Probe) {
        if (-not (Test-Path -LiteralPath $Probe -PathType Leaf)) { throw "通过 -Probe 指定的程序集不存在：$Probe" }
        return (Resolve-Path -LiteralPath $Probe).ProviderPath
    }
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
    if (Test-Path -LiteralPath $yamlPath -PathType Leaf) {
        $m = Read-GalExtensionManifest $yamlPath
        if ($m -and $m['Module']) {
            $candidate = Join-Path $dirFull $m['Module']
            if (Test-Path -LiteralPath $candidate -PathType Leaf) { return (Resolve-Path -LiteralPath $candidate).ProviderPath }
        }
    }
    $dll = Get-ChildItem -LiteralPath $dirFull -Filter '*.dll' -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -ne 'Playnite.SDK.dll' -and $_.Name -notlike '*.resources.dll' } |
        Sort-Object @{ Expression = { if ($_.Name -like '*Metadata.dll') { 0 } else { 1 } } }, Name |
        Select-Object -First 1
    if (-not $dll) { throw "在目录 $dirFull 中未找到可测试的插件 DLL（已排除 Playnite.SDK.dll）。" }
    return $dll.FullName
}

function Get-UiTextSnapshot {
    param($Root)
    $result = New-Object System.Collections.Generic.List[string]
    $queue = New-Object System.Collections.Queue
    $queue.Enqueue($Root)
    while ($queue.Count -gt 0) {
        $node = $queue.Dequeue()
        if ($null -eq $node) { continue }

        if ($node -is [System.Windows.Controls.TextBlock]) {
            $result.Add([string]$node.Text)
        }
        elseif ($node -is [System.Windows.Controls.CheckBox]) {
            if ($null -ne $node.Content) { $result.Add([string]$node.Content) }
        }
        elseif ($node -is [System.Windows.Controls.ComboBox]) {
            $items = @()
            foreach ($item in $node.Items) { $items += ([string]$item) }
            $result.Add('[combo] ' + ($items -join ' | ') + ' => ' + $node.SelectedItem)
        }
        elseif ($node -is [System.Windows.Controls.TextBox]) {
            $result.Add('[textbox] ' + $node.Text)
        }
        elseif ($node -is [System.Windows.Controls.PasswordBox]) {
            # Record presence only; never read Password content.
            $result.Add('[passwordbox]')
        }

        if ($node -is [System.Windows.Controls.Panel]) {
            foreach ($child in $node.Children) { $queue.Enqueue($child) }
        }
        elseif ($node -is [System.Windows.Controls.ContentControl]) {
            if ($null -ne $node.Content -and -not ($node -is [System.Windows.Controls.CheckBox]) -and -not ($node -is [System.Windows.Controls.ComboBox])) {
                $queue.Enqueue($node.Content)
            }
        }
        elseif ($node -is [System.Windows.Controls.Decorator]) {
            if ($null -ne $node.Child) { $queue.Enqueue($node.Child) }
        }
    }
    return @($result)
}

function Find-FirstComboBox($Root) {
    $queue = New-Object System.Collections.Queue
    $queue.Enqueue($Root)
    while ($queue.Count -gt 0) {
        $node = $queue.Dequeue()
        if ($null -eq $node) { continue }
        if ($node -is [System.Windows.Controls.ComboBox]) { return $node }
        if ($node -is [System.Windows.Controls.Panel]) {
            foreach ($child in $node.Children) { $queue.Enqueue($child) }
        } elseif ($node -is [System.Windows.Controls.ContentControl]) {
            if ($null -ne $node.Content) { $queue.Enqueue($node.Content) }
        } elseif ($node -is [System.Windows.Controls.Decorator]) {
            if ($null -ne $node.Child) { $queue.Enqueue($node.Child) }
        }
    }
    return $null
}

$targetDll = Resolve-TargetDll
$dir = Split-Path -Parent $targetDll
Write-Host "Testing assembly : $targetDll" -ForegroundColor Cyan

$sdkLocal = Join-Path $dir 'Playnite.SDK.dll'
if (Test-Path -LiteralPath $sdkLocal -PathType Leaf) { $sdkPath = (Resolve-Path -LiteralPath $sdkLocal).ProviderPath }
else { $sdkPath = Get-PlayniteSdkPath -PlayniteDir $PlayniteDir -PlayniteSdk $PlayniteSdk -ProjectRoot $root }

# Load from bytes: avoids file locks and load-context mismatches.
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

try {
    $asm = [Reflection.Assembly]::Load([System.IO.File]::ReadAllBytes($targetDll))

    $settingsType = $asm.GetType('GalgameMetadata.Playnite.PluginSettings')
    $viewType = $asm.GetType('GalgameMetadata.Playnite.SettingsView')
    if ($null -eq $settingsType -or $null -eq $viewType) {
        throw "在程序集 $targetDll 中未找到 GalgameMetadata.Playnite.PluginSettings 或 SettingsView 类型。"
    }

    $lines = New-Object System.Collections.Generic.List[string]
    $pairsByCase = @{}

    foreach ($lang in @('zh', 'en')) {
        foreach ($case in @(@('Kungal', 'https://www.kungal.com/', $false), @('TouchGAL', 'https://www.touchgal.ink/', $true))) {
            $siteName = [string]$case[0]
            $siteUrl  = [string]$case[1]
            $showToken = [bool]$case[2]

            $settings = [Activator]::CreateInstance($settingsType)
            $settings.UiLanguage = $lang
            $view = [Activator]::CreateInstance($viewType, [object[]]@($settings, $siteName, $siteUrl, $showToken))
            if ($null -eq $view.Content) { throw "SettingsView.Content 为空（lang=$lang, site=$siteName）。" }

            $texts = @(Get-UiTextSnapshot $view)
            $nonEmpty = @($texts | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
            if ($nonEmpty.Count -eq 0) { throw "提取到的设置界面文本为空（lang=$lang, site=$siteName）！" }

            # Key text assertions.
            $expectedTitle = if ($lang -eq 'zh') { '元数据设置' } else { 'metadata settings' }
            $expectedLangLabel = if ($lang -eq 'zh') { '界面语言' } else { 'Language' }
            $expectedSourceLabel = if ($lang -eq 'zh') { '数据来源：' } else { 'Data source:' }

            if (-not @($nonEmpty | Where-Object { $_ -and $_.Contains($expectedTitle) })) {
                throw "关键标题文本缺失或语言不正确：期望包含 '$expectedTitle'（lang=$lang, site=$siteName）。"
            }
            if ($nonEmpty -notcontains $expectedLangLabel) {
                throw "关键语言标签缺失：期望精确存在 '$expectedLangLabel'（lang=$lang, site=$siteName）。"
            }
            if (-not @($nonEmpty | Where-Object { $_ -and $_.StartsWith($expectedSourceLabel) })) {
                throw "数据来源标签缺失：期望以 '$expectedSourceLabel' 开头（lang=$lang, site=$siteName）。"
            }
            if ($showToken) {
                $tokenKey = if ($lang -eq 'zh') { 'API 令牌' } else { 'API token' }
                if (-not @($nonEmpty | Where-Object { $_ -and $_.Contains($tokenKey) })) {
                    throw "TouchGAL 令牌设置的关键文本缺失：期望包含 '$tokenKey'（lang=$lang）。"
                }
            }

            $caseKey = "$siteName|$showToken"
            if (-not $pairsByCase.ContainsKey($caseKey)) { $pairsByCase[$caseKey] = @{} }
            $pairsByCase[$caseKey][$lang] = $nonEmpty

            $lines.Add("=== $lang / $siteName ===")
            foreach ($t in $texts) { $lines.Add('  ' + $t) }
        }
    }

    # Assert zh and en renders differ for every case.
    foreach ($key in $pairsByCase.Keys) {
        $pair = $pairsByCase[$key]
        if (-not $pair.ContainsKey('zh') -or -not $pair.ContainsKey('en')) { throw "内部测试矩阵缺少 zh/en 对照：$key" }
        if (($pair['zh'] -join "`n") -ceq ($pair['en'] -join "`n")) {
            throw "语言切换断言失败：场景 '$key' 在 zh 和 en 下渲染出的文本完全相同！多语言未生效。"
        }
    }

    # Real UI interaction test: change the language ComboBox and verify Rebuild updates visible labels.
    $s2 = [Activator]::CreateInstance($settingsType)
    $s2.UiLanguage = 'zh'
    $v2 = [Activator]::CreateInstance($viewType, [object[]]@($s2, 'Ymgal', 'https://www.ymgal.games/', $false))
    $beforeSwitch = @(Get-UiTextSnapshot $v2 | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    if ($beforeSwitch -notcontains '界面语言') { throw '交互切换测试初始状态应为中文（未找到“界面语言”标签）。' }

    $langCombo = Find-FirstComboBox $v2.Content
    if ($null -eq $langCombo) { throw '未在 SettingsView 中找到界面语言 ComboBox。' }
    $langCombo.SelectedIndex = 1   # 'English'
    # Drain pending Dispatcher work items (Rebuild scheduled via BeginInvoke). Save callback is null so nothing writes to disk.
    [void]$v2.Dispatcher.Invoke([System.Action]{}, [System.Windows.Threading.DispatcherPriority]::Normal)

    if ($s2.UiLanguage -ne 'en') { throw "切换语言下拉框后 settings.UiLanguage 未变为 'en'（实际为 '$($s2.UiLanguage)'）。" }
    $afterSwitch = @(Get-UiTextSnapshot $v2 | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    if ($afterSwitch -notcontains 'Language' -or -not @($afterSwitch | Where-Object { $_.Contains('metadata settings') })) {
        throw '语言下拉框切换为 English 后，界面文本未刷新为英文（Rebuild 未生效或文本未变化）！'
    }
    if (($beforeSwitch -join "`n") -ceq ($afterSwitch -join "`n")) {
        throw '语言下拉框切换前后界面文本快照完全一致！'
    }

    # Switch back to zh and confirm restoration.
    $langCombo2 = Find-FirstComboBox $v2.Content
    if ($null -eq $langCombo2) { throw '切换后重建的 SettingsView 中未找到语言 ComboBox。' }
    $langCombo2.SelectedIndex = 0
    [void]$v2.Dispatcher.Invoke([System.Action]{}, [System.Windows.Threading.DispatcherPriority]::Normal)
    $backToZh = @(Get-UiTextSnapshot $v2 | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    if ($backToZh -notcontains '界面语言') { throw '切回中文后界面文本未恢复为中文！' }

    $outDirParent = Split-Path -Parent $OutFile
    if ($outDirParent -and -not (Test-Path -LiteralPath $outDirParent)) {
        New-Item -ItemType Directory -Path $outDirParent -Force | Out-Null
    }
    [System.IO.File]::WriteAllLines($OutFile, $lines.ToArray(), (New-Object System.Text.UTF8Encoding($false)))

    Write-Host ("i18n.txt written to: {0} ({1} lines)" -f $OutFile, $lines.Count) -ForegroundColor DarkGray
    Write-Host 'OK: all i18n assertions passed (zh/en render, key labels non-empty, ComboBox live language switch zh->en->zh).' -ForegroundColor Green
}
finally {
    [AppDomain]::CurrentDomain.remove_AssemblyResolve($resolveHandler)
}
