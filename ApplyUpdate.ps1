param(
    [string]$ModRoot = '',
    [int]$WaitPid = 0,
    [string]$HostExe = '',
    [string]$ReadyEvent = '',
    [switch]$Relaunch,
    [switch]$Quiet
)

$ErrorActionPreference = 'Stop'
try { Add-Type -AssemblyName System.Windows.Forms } catch {}

if ([string]::IsNullOrWhiteSpace($ModRoot)) {
    $ModRoot = $PSScriptRoot
}
$ModRoot = [System.IO.Path]::GetFullPath($ModRoot)
$StagingDir = Join-Path $ModRoot 'update_staging'
$PendingPath = Join-Path $StagingDir 'pending_update.json'
$BackupRoot = Join-Path $ModRoot 'update_backup'
$recoveryPath = Join-Path $BackupRoot 'recovery_required.txt'
$backupDir = Join-Path $BackupRoot ((Get-Date -Format 'yyyyMMdd-HHmmss-fff') + '-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
$LogPath = Join-Path $ModRoot 'BaoMiHuaPlus_update.log'

function Write-UpdateLog([string]$Msg) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Msg
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch {}
}

function Show-Alert([string]$Text, [string]$Title = 'BaoMiHua+ 更新程序', [string]$Icon = 'Error') {
    if ($Quiet) { return }
    try {
        $iconEnum = [System.Windows.Forms.MessageBoxIcon]::$Icon
        [void][System.Windows.Forms.MessageBox]::Show($Text, $Title, [System.Windows.Forms.MessageBoxButtons]::OK, $iconEnum)
    } catch {}
}

# Never follow a junction into another installation or a user's data directory.
function Assert-UpdatePath([string]$Path) {
    $base = $ModRoot.TrimEnd('\', '/') + '\'
    $full = [IO.Path]::GetFullPath($Path).TrimEnd('\', '/')
    if (-not $full.StartsWith($base, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Path outside plugin directory: $Path"
    }
    while ($full.Length -ge $base.Length) {
        if ((Test-Path -LiteralPath $full) -and
            ((Get-Item -LiteralPath $full -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Cannot update through a link: $full"
        }
        $full = [IO.Path]::GetDirectoryName($full)
    }
}

function Get-UpdateFiles([string]$Directory) {
    foreach ($item in (Get-ChildItem -LiteralPath $Directory -Force)) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Link in update directory: $($item.FullName)" }
        if ($item.PSIsContainer) { Get-UpdateFiles $item.FullName } else { $item }
    }
}

function Install-UpdateFile([string]$Source, [string]$Destination, [bool]$Overwrite) {
    # Never copy over a live file. A failed copy or restore only leaves a disposable temp file.
    $parent = [IO.Path]::GetDirectoryName($Destination)
    [void][IO.Directory]::CreateDirectory($parent)
    $temp = Join-Path $parent ([IO.Path]::GetRandomFileName())
    $output = [IO.File]::Open($temp, 'CreateNew', 'Write', 'None')
    try {
        try {
            $sourceStream = [IO.File]::OpenRead($Source)
            try { $sourceStream.CopyTo($output) } finally { $sourceStream.Dispose() }
        } finally { $output.Dispose() }
        for ($attempt = 1; $attempt -le 5; $attempt++) {
            try {
                if ($Overwrite) { [IO.File]::Replace($temp, $Destination, [NullString]::Value) }
                else { [IO.File]::Move($temp, $Destination) }
                break
            } catch {
                if ($attempt -eq 5) { throw }
                Start-Sleep -Milliseconds 400
            }
        }
    } finally {
        if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) }
    }
}

function Reject-Update([string]$Reason, [int]$Code) {
    Write-UpdateLog $Reason
    try {
        [void][IO.Directory]::CreateDirectory($backupDir)
        [IO.File]::Move($PendingPath, (Join-Path $backupDir 'failed_update.json'))
    } catch {
        Write-UpdateLog "Could not quarantine pending update: $($_.Exception.Message)"
        exit 12
    }
    exit $Code
}

function Wait-HostExit {
    if ($WaitPid -gt 0) {
        $hostProcess = Get-Process -Id $WaitPid -ErrorAction SilentlyContinue
        if ($hostProcess -and -not $hostProcess.WaitForExit(20000)) {
            throw "PID $WaitPid did not exit. Update remains staged."
        }
    }
    $dllPath = Join-Path $ModRoot 'dist\BaoMiHuaPlus.dll'
    if (Test-Path -LiteralPath $dllPath) {
        $deadline = (Get-Date).AddSeconds(6)
        do {
            try {
                $file = [IO.File]::Open($dllPath, 'Open', 'ReadWrite', 'None')
                $file.Dispose()
                return
            } catch [IO.IOException] {
                Start-Sleep -Milliseconds 250
            }
        } while ((Get-Date) -lt $deadline)
        throw 'Plugin DLL still in use. Update remains staged.'
    }
}

function Start-UpdatedClient {
    $launcher = Join-Path $ModRoot 'LaunchBaoMiHua.ps1'
    if (-not (Test-Path -LiteralPath $launcher -PathType Leaf)) { throw 'LaunchBaoMiHua.ps1 missing' }
    $options = @{}
    if ($HostExe) { $options.ExePath = $HostExe }
    if ((Get-Command -Name $launcher).Parameters.ContainsKey('AfterUpdate')) { $options.AfterUpdate = $true }
    Write-UpdateLog 'Relaunching via PowerShell launcher...'
    & $launcher @options
    if ($LASTEXITCODE -ne 0) { throw "Launcher exited with code $LASTEXITCODE" }
}

Write-UpdateLog "=== ApplyUpdate started (ModRoot=$ModRoot, WaitPid=$WaitPid, Relaunch=$Relaunch) ==="

try {
    Assert-UpdatePath $PendingPath
    Assert-UpdatePath $backupDir
    if (Test-Path -LiteralPath $recoveryPath) { throw "Unfinished update. See $recoveryPath" }
} catch {
    Write-UpdateLog $_.Exception.Message
    Show-Alert "无法安全应用更新，请先检查更新日志：$LogPath"
    exit 12
}

if (-not (Test-Path -LiteralPath $PendingPath -PathType Leaf)) {
    Write-UpdateLog "No pending_update.json found; exiting."
    exit 0
}

try {
    $pending = Get-Content -LiteralPath $PendingPath -Encoding UTF8 -Raw | ConvertFrom-Json
} catch {
    Reject-Update "Failed to parse pending_update.json: $($_.Exception.Message)" 1
}

try {
    # Releases use payload\ or a single wrapper directory beneath it.
    $payloadRoot = Join-Path $StagingDir 'payload'
    $payloadDir = [IO.Path]::GetFullPath([string]$pending.PayloadDir).TrimEnd('\', '/')
    if ($payloadDir -ine $payloadRoot -and [IO.Path]::GetDirectoryName($payloadDir) -ine $payloadRoot) {
        throw "Unexpected payload directory: $payloadDir"
    }
    Assert-UpdatePath $payloadDir
    if (-not (Test-Path -LiteralPath $payloadDir -PathType Container)) { throw "PayloadDir missing: $payloadDir" }
} catch {
    Reject-Update $_.Exception.Message 2
}

$stagedDll = Join-Path $payloadDir 'dist\BaoMiHuaPlus.dll'
if (-not (Test-Path -LiteralPath $stagedDll -PathType Leaf)) {
    Reject-Update "Staged DLL missing: $stagedDll" 3
}

try {
    if ($Relaunch -and -not (Test-Path -LiteralPath (Join-Path $payloadDir 'LaunchBaoMiHua.ps1') -PathType Leaf)) {
        throw 'Staged launcher missing'
    }
    if ($ReadyEvent) {
        $ready = [Threading.EventWaitHandle]::OpenExisting($ReadyEvent)
        try { [void]$ready.Set() } finally { $ready.Dispose() }
        Write-UpdateLog "Updater ready. Waiting for PID $WaitPid."
    }
    Wait-HostExit
} catch {
    Write-UpdateLog "Update deferred: $($_.Exception.Message)"
    exit 4
}

# Files & directories that MUST be preserved (user data & runtime state)
$preserveSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
foreach ($name in @(
    'config.json',
    'actor_index.json',
    'baomihua_path.txt',
    'update_state.json',
    'shortcut_backup.json',
    'BaoMiHuaPlus.log',
    'BaoMiHuaPlus_update.log'
)) { [void]$preserveSet.Add($name) }
if ($pending.PreserveFiles) {
    foreach ($pf in $pending.PreserveFiles) {
        if (-not [string]::IsNullOrWhiteSpace($pf)) { [void]$preserveSet.Add([string]$pf) }
    }
}

# Keep a marker outside staging until either the update or its rollback is complete.
# A second launcher must not consume the same manifest or open a mixed installation.
$failedManifest = Join-Path $backupDir 'failed_update.json'
$installedManifest = Join-Path $backupDir 'installed_update.json'
try {
    [void][IO.Directory]::CreateDirectory($backupDir)
    $marker = [IO.File]::Open($recoveryPath, 'CreateNew', 'Write', 'None')
    try {
        $data = [Text.Encoding]::UTF8.GetBytes($backupDir)
        $marker.Write($data, 0, $data.Length)
    } finally { $marker.Dispose() }
} catch {
    Write-UpdateLog "Cannot begin update: $($_.Exception.Message)"
    Show-Alert "无法创建更新备份或有更新尚未完成。请检查：$LogPath"
    exit 12
}

$plan = New-Object System.Collections.Generic.List[object]
$changed = New-Object System.Collections.Generic.List[object]
try {
    # Consume the manifest before the first write, including on silent startup.
    [IO.File]::Move($PendingPath, $failedManifest)
    $payloadFiles = @(Get-UpdateFiles $payloadDir | Sort-Object FullName)
    foreach ($pf in $payloadFiles) {
        $rel = $pf.FullName.Substring($payloadDir.Length + 1)
        $topSeg = ($rel -split '[\\/]')[0]
        if ($preserveSet.Contains($rel) -or $preserveSet.Contains($topSeg)) { continue }
        if ($topSeg -like 'config.json.corrupt.*.bak' -or $topSeg -like 'config.json.*.tmp') { continue }
        if ($topSeg -in 'update_staging', 'update_backup', 'failed_update.json', 'installed_update.json', 'recovery_plan.json') { continue }

        $dest = Join-Path $ModRoot $rel
        Assert-UpdatePath $dest
        if ([IO.Directory]::Exists($dest)) { throw "File conflicts with directory: $dest" }
        $backup = $null
        if ([IO.File]::Exists($dest)) {
            $backup = Join-Path $backupDir $rel
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($backup))
            [IO.File]::Copy($dest, $backup)
        }
        $plan.Add([pscustomobject]@{ Source = $pf.FullName; Dest = $dest; Backup = $backup; Relative = $rel })
    }
    # Manual recovery after a power loss also needs the list of files with no prior version.
    $recoveryPlan = @($plan | ForEach-Object {
        [pscustomobject]@{ Path = $_.Relative; HadOriginal = [bool]$_.Backup }
    })
    [IO.File]::WriteAllText((Join-Path $backupDir 'recovery_plan.json'), (ConvertTo-Json -InputObject $recoveryPlan))
    Write-UpdateLog "Backup ready: $backupDir"

    foreach ($item in $plan) {
        Install-UpdateFile $item.Source $item.Dest ([bool]$item.Backup)
        $changed.Add($item)
    }
    [IO.File]::Move($failedManifest, $installedManifest)
    [IO.File]::Delete($recoveryPath)
    Write-UpdateLog "Successfully applied v$($pending.TargetVersion) ($($changed.Count) file(s) updated)."
} catch {
    $errMsg = $_.Exception.Message
    Write-UpdateLog "ERROR during apply: $errMsg. Initiating rollback..."
    $errors = New-Object System.Collections.Generic.List[string]
    # Deleting the marker may fail after the manifest has already been renamed.
    try {
        if ([IO.File]::Exists($installedManifest)) { [IO.File]::Move($installedManifest, $failedManifest) }
        if (-not [IO.File]::Exists($failedManifest)) { throw 'Could not isolate failed manifest' }
    } catch { $errors.Add($_.Exception.Message) }
    for ($i = $changed.Count - 1; $i -ge 0; $i--) {
        $item = $changed[$i]
        try {
            Assert-UpdatePath $item.Dest
            if ($item.Backup) {
                Install-UpdateFile $item.Backup $item.Dest ([IO.File]::Exists($item.Dest))
                if ((Get-FileHash -LiteralPath $item.Dest).Hash -ne (Get-FileHash -LiteralPath $item.Backup).Hash) {
                    throw 'Restored content does not match backup'
                }
            } else {
                [IO.File]::Delete($item.Dest)
            }
        } catch {
            $errors.Add("$($item.Dest): $($_.Exception.Message)")
        }
    }
    if ($errors.Count -eq 0) {
        try { [IO.File]::Delete($recoveryPath) } catch { $errors.Add($_.Exception.Message) }
    }
    if ($errors.Count -gt 0) {
        Write-UpdateLog "Rollback incomplete: $($errors -join ' | '). Backup: $backupDir"
        Show-Alert "更新失败，未能完成回滚。已停止启动，请先从备份恢复并检查日志。`n备份：$backupDir`n日志：$LogPath"
        exit 12
    }
    Write-UpdateLog "Rollback completed ($($changed.Count) change(s) reverted). Failed manifest: $failedManifest"
    Show-Alert "应用 BaoMiHua+ v$($pending.TargetVersion) 更新失败，已自动回滚到旧版本。`n`n原因：$errMsg`n详情日志：$LogPath" 'BaoMiHua+ 更新失败（已回滚）' 'Error'
    if ($Relaunch) {
        try { Start-UpdatedClient } catch { Write-UpdateLog "Rollback relaunch failed: $($_.Exception.Message)" }
    }
    exit 10
}

# Cleanup never rolls back a committed update. Keep failed backups for diagnosis.
try {
    $oldBackups = Get-ChildItem -LiteralPath $BackupRoot -Directory |
        Where-Object { $_.Name -match '^\d{8}-\d{6}-\d{3}-[0-9a-f]{8}$' -and
            [IO.File]::Exists((Join-Path $_.FullName 'installed_update.json')) } |
        Sort-Object Name -Descending | Select-Object -Skip 3
    foreach ($ob in $oldBackups) {
        Assert-UpdatePath $ob.FullName
        $null = Get-UpdateFiles $ob.FullName
        Remove-Item -LiteralPath $ob.FullName -Recurse -Force
    }
    Assert-UpdatePath $payloadDir
    $null = Get-UpdateFiles $payloadDir
    Remove-Item -LiteralPath $payloadDir -Recurse -Force
} catch { Write-UpdateLog "Cleanup deferred: $($_.Exception.Message)" }

# A launcher error does not invalidate a successfully installed package.
if ($Relaunch) {
    try {
        Start-UpdatedClient
        Write-UpdateLog 'Relaunch completed.'
    } catch {
        Write-UpdateLog "Relaunch failed: $($_.Exception.Message)"
        Show-Alert "插件已更新，但启动客户端失败。请运行 LaunchBaoMiHua.vbs。`n详情日志：$LogPath" 'BaoMiHua+ 启动失败' 'Warning'
        exit 11
    }
}
exit 0
