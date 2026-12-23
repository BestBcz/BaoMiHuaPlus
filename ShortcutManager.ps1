param(
    [ValidateSet('Install', 'Uninstall', 'Status')]
    [string]$Mode = 'Install',
    [string]$ExePath = '',
    [switch]$Quiet
)

$ErrorActionPreference = 'Stop'
try { Add-Type -AssemblyName System.Windows.Forms } catch {}
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch {}

$ModRoot = $PSScriptRoot
$VbsLauncher = Join-Path $ModRoot 'LaunchBaoMiHua.vbs'
$PsLauncher = Join-Path $ModRoot 'LaunchBaoMiHua.ps1'
$BackupFile = Join-Path $ModRoot 'shortcut_backup.json'
$PathCacheFile = Join-Path $ModRoot 'baomihua_path.txt'
$WscriptExe = Join-Path $env:SystemRoot 'System32\wscript.exe'

function Show-Box([string]$Text, [string]$Title = 'BaoMiHua+ 快捷方式管理', [string]$Icon = 'Information') {
    if ($Quiet) {
        Write-Output $Text
        return
    }
    try {
        $iconEnum = [System.Windows.Forms.MessageBoxIcon]::$Icon
        [void][System.Windows.Forms.MessageBox]::Show($Text, $Title, [System.Windows.Forms.MessageBoxButtons]::OK, $iconEnum)
    } catch {
        Write-Output $Text
    }
}

function Load-Backup {
    if (-not (Test-Path -LiteralPath $BackupFile -PathType Leaf)) {
        return @{ version = 1; items = @() }
    }
    try {
        $obj = Get-Content -LiteralPath $BackupFile -Encoding UTF8 -Raw | ConvertFrom-Json
        $items = @()
        if ($obj -and $obj.items) { $items = @($obj.items) }
        return @{ version = 1; items = $items }
    } catch {
        return @{ version = 1; items = @() }
    }
}

function Save-Backup($ItemsList) {
    $payload = [ordered]@{
        version = 1
        updatedAt = (Get-Date).ToString('o')
        modRoot = $ModRoot
        items = @($ItemsList)
    }
    $json = $payload | ConvertTo-Json -Depth 6
    $tmp = "$BackupFile.tmp.$PID"
    [System.IO.File]::WriteAllText($tmp, $json, (New-Object System.Text.UTF8Encoding($false)))
    Move-Item -LiteralPath $tmp -Destination $BackupFile -Force
}

function Get-ShortcutScanRoots {
    $roots = New-Object System.Collections.Generic.List[object]
    $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

    function Add-Root([string]$Path, [string]$Label, [bool]$Recursive) {
        if ([string]::IsNullOrWhiteSpace($Path)) { return }
        if (-not (Test-Path -LiteralPath $Path -PathType Container)) { return }
        $full = [System.IO.Path]::GetFullPath($Path)
        if ($seen.Add($full)) {
            $roots.Add([PSCustomObject]@{ Path = $full; Label = $Label; Recursive = $Recursive })
        }
    }

    Add-Root ([Environment]::GetFolderPath('Desktop')) '桌面' $false
    if ($env:OneDrive) { Add-Root (Join-Path $env:OneDrive 'Desktop') '桌面' $false }
    if ($env:OneDriveCommercial) { Add-Root (Join-Path $env:OneDriveCommercial 'Desktop') '桌面' $false }
    Add-Root ([Environment]::GetFolderPath('CommonDesktopDirectory')) '公共桌面' $false
    Add-Root (Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs') '开始菜单' $true
    Add-Root (Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs') '公共开始菜单' $true
    Add-Root (Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\Startup') '开机自启' $false
    Add-Root (Join-Path $env:APPDATA 'Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar') '任务栏' $false
    Add-Root (Join-Path $env:APPDATA 'Microsoft\Internet Explorer\Quick Launch\User Pinned\StartMenu') '开始屏幕' $false

    return $roots
}

function Resolve-BaoMiHuaExe {
    if (-not [string]::IsNullOrWhiteSpace($ExePath) -and (Test-Path -LiteralPath $ExePath -PathType Leaf)) {
        if ([System.IO.Path]::GetFileName($ExePath) -ieq 'BaoMiHua.exe') { return $ExePath }
    }
    if (Test-Path -LiteralPath $PsLauncher -PathType Leaf) {
        $out = & $PsLauncher -ResolveOnly 2>$null
        foreach ($line in @($out)) {
            if ($line -match '^EXE=(.+)$') {
                $cand = $Matches[1].Trim()
                if (Test-Path -LiteralPath $cand -PathType Leaf) { return $cand }
            }
        }
    }
    if (-not $Quiet) {
        $dlg = New-Object System.Windows.Forms.OpenFileDialog
        $dlg.Title = '请选择网易爆米花主程序 (BaoMiHua.exe)'
        $dlg.Filter = '网易爆米花 (BaoMiHua.exe)|BaoMiHua.exe|所有程序 (*.exe)|*.exe'
        $dlg.CheckFileExists = $true
        if ($dlg.ShowDialog() -eq [System.Windows.Forms.DialogResult]::OK) {
            return $dlg.FileName
        }
    }
    return $null
}

function Test-IsOfficialBaoMiHuaShortcut($Sc) {
    $t = [string]$Sc.TargetPath
    if ([string]::IsNullOrWhiteSpace($t)) { return $false }
    return ([System.IO.Path]::GetFileName($t) -ieq 'BaoMiHua.exe')
}

function Test-IsAlreadyModShortcut($Sc) {
    $t = [string]$Sc.TargetPath
    $a = [string]$Sc.Arguments
    if ([string]::IsNullOrWhiteSpace($t)) { return $false }
    $leaf = [System.IO.Path]::GetFileName($t)
    if ($leaf -ieq 'wscript.exe' -and $a -match 'LaunchBaoMiHua\.vbs') { return $true }
    if ($leaf -ieq 'powershell.exe' -and $a -match 'LaunchBaoMiHua\.ps1') { return $true }
    return $false
}

$wsh = New-Object -ComObject WScript.Shell

if ($Mode -eq 'Status') {
    $bak = Load-Backup
    $active = @($bak.items | Where-Object { $_.path -and (Test-Path -LiteralPath $_.path -PathType Leaf) })
    $locs = @($active | ForEach-Object { $_.location } | Select-Object -Unique)
    $res = [ordered]@{
        installed = ($active.Count -gt 0)
        count = $active.Count
        locations = $locs
    }
    Write-Output ($res | ConvertTo-Json -Compress)
    exit 0
}

if ($Mode -eq 'Uninstall') {
    $bak = Load-Backup
    if ($bak.items.Count -eq 0) {
        Show-Box '当前没有已接管的官方快捷方式记录。' 'BaoMiHua+ 恢复原版' 'Information'
        exit 0
    }

    $restored = 0
    $removed = 0
    $failed = New-Object System.Collections.Generic.List[string]

    foreach ($item in $bak.items) {
        $lnkPath = [string]$item.path
        if ([string]::IsNullOrWhiteSpace($lnkPath) -or -not (Test-Path -LiteralPath $lnkPath -PathType Leaf)) { continue }
        try {
            if ($item.createdByMod -eq $true) {
                Remove-Item -LiteralPath $lnkPath -Force
                $removed++
            } else {
                $sc = $wsh.CreateShortcut($lnkPath)
                $sc.TargetPath = [string]$item.originalTargetPath
                $sc.Arguments = [string]$item.originalArguments
                $sc.WorkingDirectory = [string]$item.originalWorkingDirectory
                if (-not [string]::IsNullOrWhiteSpace([string]$item.originalIconLocation)) {
                    $sc.IconLocation = [string]$item.originalIconLocation
                }
                if ($null -ne $item.originalDescription) {
                    $sc.Description = [string]$item.originalDescription
                }
                $sc.Save()
                $restored++
            }
        } catch {
            $failed.Add("$lnkPath ($($_.Exception.Message))")
        }
    }

    if ($failed.Count -eq 0) {
        try { Remove-Item -LiteralPath $BackupFile -Force -ErrorAction SilentlyContinue } catch {}
        Show-Box "已成功恢复 $restored 个官方快捷方式$(if ($removed -gt 0) { "，并移除 $removed 个新建快捷方式" })。现在点击图标将以原版官方模式启动网易爆米花。" 'BaoMiHua+ 已恢复原版' 'Information'
        exit 0
    } else {
        Show-Box "已恢复 $restored 个快捷方式，但有 $($failed.Count) 个因权限不足未能恢复（可能需要右键以管理员身份运行 Uninstall.cmd）：`n$($failed -join "`n")" 'BaoMiHua+ 部分恢复' 'Warning'
        exit 1
    }
}

# === Mode: Install ===
if (-not (Test-Path -LiteralPath $VbsLauncher -PathType Leaf)) {
    Show-Box "未找到启动器文件 LaunchBaoMiHua.vbs，请确认插件目录完整。" 'BaoMiHua+ 接管失败' 'Error'
    exit 1
}

$baoMiHuaExe = Resolve-BaoMiHuaExe
if (-not $baoMiHuaExe) {
    Show-Box "未能自动定位网易爆米花 (BaoMiHua.exe)，请确认已安装网易爆米花 PC 端。" 'BaoMiHua+ 接管失败' 'Warning'
    exit 2
}

try {
    [System.IO.File]::WriteAllText($PathCacheFile, $baoMiHuaExe, (New-Object System.Text.UTF8Encoding($false)))
} catch {}

$existingBackup = Load-Backup
$backupByPath = @{}
foreach ($b in $existingBackup.items) {
    if ($b.path) { $backupByPath[[string]$b.path.ToLowerInvariant()] = $b }
}

$updatedItems = New-Object System.Collections.Generic.List[object]
$touchedPaths = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
$patchedLocations = New-Object System.Collections.Generic.List[string]
$skippedReadOnly = New-Object System.Collections.Generic.List[string]

foreach ($root in (Get-ShortcutScanRoots)) {
    $lnks = if ($root.Recursive) {
        @(Get-ChildItem -LiteralPath $root.Path -Filter '*.lnk' -Recurse -ErrorAction SilentlyContinue)
    } else {
        @(Get-ChildItem -LiteralPath $root.Path -Filter '*.lnk' -ErrorAction SilentlyContinue)
    }

    foreach ($lnk in $lnks) {
        try {
            $sc = $wsh.CreateShortcut($lnk.FullName)
            $isOfficial = Test-IsOfficialBaoMiHuaShortcut $sc
            $isMod = Test-IsAlreadyModShortcut $sc
            if (-not $isOfficial -and -not $isMod) { continue }

            # Skip standalone "网易爆米花 (BaoMiHua+)" created by old CreateDesktopShortcut.vbs if an official shortcut exists
            $key = $lnk.FullName.ToLowerInvariant()
            $prevRecord = $backupByPath[$key]

            $origTarget = if ($prevRecord -and $prevRecord.originalTargetPath) { [string]$prevRecord.originalTargetPath } elseif ($isOfficial) { [string]$sc.TargetPath } else { $baoMiHuaExe }
            $origArgs = if ($prevRecord -and $null -ne $prevRecord.originalArguments) { [string]$prevRecord.originalArguments } elseif ($isOfficial) { [string]$sc.Arguments } else { '' }
            $origWorkDir = if ($prevRecord -and $prevRecord.originalWorkingDirectory) { [string]$prevRecord.originalWorkingDirectory } elseif ($isOfficial) { [string]$sc.WorkingDirectory } else { Split-Path -Parent $baoMiHuaExe }
            $origIcon = if ($prevRecord -and $prevRecord.originalIconLocation) { [string]$prevRecord.originalIconLocation } else { [string]$sc.IconLocation }
            $origDesc = if ($prevRecord -and $null -ne $prevRecord.originalDescription) { [string]$prevRecord.originalDescription } else { [string]$sc.Description }
            $createdByMod = if ($prevRecord -and $prevRecord.createdByMod -eq $true) { $true } else { $false }

            $newArgs = "//nologo `"$VbsLauncher`""
            if (-not [string]::IsNullOrWhiteSpace($origArgs)) {
                $newArgs += " $origArgs"
            }

            $sc.TargetPath = $WscriptExe
            $sc.Arguments = $newArgs
            $sc.WorkingDirectory = $ModRoot
            $sc.IconLocation = "$baoMiHuaExe,0"
            if ([string]::IsNullOrWhiteSpace($sc.Description)) {
                $sc.Description = '网易爆米花 (已启用 BaoMiHua+ 增强插件)'
            }
            $sc.WindowStyle = 1
            $sc.Save()

            $record = [ordered]@{
                path = $lnk.FullName
                location = $root.Label
                createdByMod = $createdByMod
                originalTargetPath = $origTarget
                originalArguments = $origArgs
                originalWorkingDirectory = $origWorkDir
                originalIconLocation = $origIcon
                originalDescription = $origDesc
            }
            $updatedItems.Add($record)
            [void]$touchedPaths.Add($lnk.FullName)
            if (-not $patchedLocations.Contains($root.Label)) { $patchedLocations.Add($root.Label) }
        } catch {
            $skippedReadOnly.Add("$($root.Label): $($lnk.Name)")
        }
    }
}

# Preserve any previous backup records that weren't re-encountered (e.g. disconnected drive)
foreach ($b in $existingBackup.items) {
    if ($b.path -and -not $touchedPaths.Contains([string]$b.path) -and (Test-Path -LiteralPath ([string]$b.path) -PathType Leaf)) {
        $updatedItems.Add($b)
    }
}

# If no official shortcut existed anywhere, create one seamlessly on user Desktop with official name & icon
if ($updatedItems.Count -eq 0) {
    $desktop = [Environment]::GetFolderPath('Desktop')
    $newLnk = Join-Path $desktop '网易爆米花.lnk'
    $sc = $wsh.CreateShortcut($newLnk)
    $sc.TargetPath = $WscriptExe
    $sc.Arguments = "//nologo `"$VbsLauncher`""
    $sc.WorkingDirectory = $ModRoot
    $sc.IconLocation = "$baoMiHuaExe,0"
    $sc.Description = '网易爆米花 (已启用 BaoMiHua+ 增强插件)'
    $sc.WindowStyle = 1
    $sc.Save()

    $updatedItems.Add([ordered]@{
        path = $newLnk
        location = '桌面'
        createdByMod = $true
        originalTargetPath = $baoMiHuaExe
        originalArguments = ''
        originalWorkingDirectory = (Split-Path -Parent $baoMiHuaExe)
        originalIconLocation = "$baoMiHuaExe,0"
        originalDescription = ''
    })
    $patchedLocations.Add('桌面')
}

Save-Backup $updatedItems

$locText = ($patchedLocations -join ' / ')
$msg = "已成功接管 $($updatedItems.Count) 个官方快捷方式（$locText）。以后直接点击原版「网易爆米花」图标即可无感启动 BaoMiHua+ 插件！随时可运行 Uninstall.cmd 或在设置页一键还原。"
if ($skippedReadOnly.Count -gt 0) {
    $msg += "`n`n注：以下公共位置快捷方式因需要管理员权限已跳过（不影响个人桌面/开始菜单/任务栏）：$($skippedReadOnly -join '、')"
}
Show-Box $msg 'BaoMiHua+ 接管成功' 'Information'
exit 0
