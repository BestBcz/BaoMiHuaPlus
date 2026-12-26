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

if (-not (Test-Path -LiteralPath $PendingPath -PathType Leaf)) {
    Write-UpdateLog "No pending_update.json found; exiting."
    exit 0
}

try {
    $pending = Get-Content -LiteralPath $PendingPath -Encoding UTF8 -Raw | ConvertFrom-Json
} catch {
    Write-UpdateLog "Failed to parse pending_update.json: $($_.Exception.Message)"
    exit 1
}

$payloadDir = [string]$pending.PayloadDir
if ([string]::IsNullOrWhiteSpace($payloadDir) -or -not (Test-Path -LiteralPath $payloadDir -PathType Container)) {
    Write-UpdateLog "PayloadDir missing: $payloadDir"
    try { Remove-Item -LiteralPath $PendingPath -Force -ErrorAction SilentlyContinue } catch {}
    exit 2
}

$stagedDll = Join-Path $payloadDir 'dist\BaoMiHuaPlus.dll'
if (-not (Test-Path -LiteralPath $stagedDll -PathType Leaf)) {
    Write-UpdateLog "Staged DLL missing: $stagedDll"
    exit 3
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

$timestamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$backupDir = Join-Path $BackupRoot $timestamp
$backedUpRelPaths = New-Object System.Collections.Generic.List[string]
$copiedRelPaths = New-Object System.Collections.Generic.List[string]

try {
    New-Item -ItemType Directory -Path $backupDir -Force | Out-Null

    $payloadRootFull = [System.IO.Path]::GetFullPath($payloadDir).TrimEnd('\', '/') + '\'
    $payloadFiles = @(Get-ChildItem -LiteralPath $payloadDir -Recurse -File)

    # Phase 1: Backup existing target files that will be overwritten
    foreach ($pf in $payloadFiles) {
        $rel = $pf.FullName.Substring($payloadRootFull.Length)
        $topSeg = ($rel -split '[\\/]')[0]
        if ($preserveSet.Contains($rel) -or $preserveSet.Contains($topSeg)) { continue }
        if ($topSeg -ieq 'update_staging' -or $topSeg -ieq 'update_backup') { continue }

        $destPath = Join-Path $ModRoot $rel
        if (Test-Path -LiteralPath $destPath -PathType Leaf) {
            $bakPath = Join-Path $backupDir $rel
            $bakParent = Split-Path -Parent $bakPath
            if (-not (Test-Path -LiteralPath $bakParent)) {
                New-Item -ItemType Directory -Path $bakParent -Force | Out-Null
            }
            Copy-Item -LiteralPath $destPath -Destination $bakPath -Force
            $backedUpRelPaths.Add($rel)
        }
    }
    Write-UpdateLog "Backed up $($backedUpRelPaths.Count) file(s) to $backupDir"

    # Phase 2: Replace files from verified staged payload
    foreach ($pf in $payloadFiles) {
        $rel = $pf.FullName.Substring($payloadRootFull.Length)
        $topSeg = ($rel -split '[\\/]')[0]
        if ($preserveSet.Contains($rel) -or $preserveSet.Contains($topSeg)) { continue }
        if ($topSeg -ieq 'update_staging' -or $topSeg -ieq 'update_backup') { continue }

        $destPath = Join-Path $ModRoot $rel
        $destParent = Split-Path -Parent $destPath
        if (-not (Test-Path -LiteralPath $destParent)) {
            New-Item -ItemType Directory -Path $destParent -Force | Out-Null
        }

        $copied = $false
        for ($attempt = 1; $attempt -le 5; $attempt++) {
            try {
                Copy-Item -LiteralPath $pf.FullName -Destination $destPath -Force
                $copied = $true
                break
            } catch {
                if ($attempt -eq 5) { throw }
                Start-Sleep -Milliseconds 400
            }
        }
        if ($copied) { $copiedRelPaths.Add($rel) }
    }

    Write-UpdateLog "Successfully applied v$($pending.TargetVersion) ($($copiedRelPaths.Count) file(s) updated)."

    # Phase 3: Prune old backups (keep latest 3)
    try {
        $oldBackups = @(Get-ChildItem -LiteralPath $BackupRoot -Directory -ErrorAction SilentlyContinue | Sort-Object Name -Descending | Select-Object -Skip 3)
        foreach ($ob in $oldBackups) {
            Remove-Item -LiteralPath $ob.FullName -Recurse -Force -ErrorAction SilentlyContinue
        }
    } catch {}

    # Phase 4: Clear pending manifest & payload (best-effort; script itself may run from update_staging\run_apply.ps1)
    try { Remove-Item -LiteralPath $PendingPath -Force -ErrorAction SilentlyContinue } catch {}
    try { Remove-Item -LiteralPath $payloadDir -Recurse -Force -ErrorAction SilentlyContinue } catch {}

}
catch {
    $errMsg = $_.Exception.Message
    Write-UpdateLog "ERROR during apply: $errMsg. Initiating rollback..."

    # Automatic rollback from backup
    try {
        foreach ($rel in $backedUpRelPaths) {
            $bakPath = Join-Path $backupDir $rel
            $destPath = Join-Path $ModRoot $rel
            if (Test-Path -LiteralPath $bakPath -PathType Leaf) {
                Copy-Item -LiteralPath $bakPath -Destination $destPath -Force -ErrorAction SilentlyContinue
            }
        }
        Write-UpdateLog "Rollback completed ($($backedUpRelPaths.Count) file(s) restored)."
    } catch {
        Write-UpdateLog "Rollback encountered error: $($_.Exception.Message)"
    }

    Show-Alert "应用 BaoMiHua+ v$($pending.TargetVersion) 更新失败，已自动回滚到旧版本。`n`n原因：$errMsg`n详情日志：$LogPath" 'BaoMiHua+ 更新失败（已回滚）' 'Error'

    if ($Relaunch) {
        try {
            if (Test-Path -LiteralPath $PendingPath) {
                Move-Item -LiteralPath $PendingPath -Destination (Join-Path $backupDir 'failed_update.json')
            }
            Start-UpdatedClient
        } catch { Write-UpdateLog "Rollback relaunch failed: $($_.Exception.Message)" }
    }
    exit 10
}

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
