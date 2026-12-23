param(
    [string]$ModRoot = '',
    [int]$WaitPid = 0,
    [string]$HostExe = '',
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
    # 1. Wait for specific PID if supplied
    if ($WaitPid -gt 0) {
        $deadline = (Get-Date).AddSeconds(12)
        while ((Get-Date) -lt $deadline) {
            $p = Get-Process -Id $WaitPid -ErrorAction SilentlyContinue
            if (-not $p) { break }
            Start-Sleep -Milliseconds 250
        }
        $still = Get-Process -Id $WaitPid -ErrorAction SilentlyContinue
        if ($still) {
            Write-UpdateLog "PID $WaitPid still alive after 12s; terminating cleanly..."
            try { Stop-Process -Id $WaitPid -Force -ErrorAction SilentlyContinue } catch {}
            Start-Sleep -Milliseconds 600
        }
    }

    # 2. Check if any BaoMiHua process still holds BaoMiHuaPlus.dll locked
    $dllPath = Join-Path $ModRoot 'dist\BaoMiHuaPlus.dll'
    if (Test-Path -LiteralPath $dllPath) {
        $deadline = (Get-Date).AddSeconds(6)
        while ((Get-Date) -lt $deadline) {
            try {
                $fs = [System.IO.File]::Open($dllPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
                $fs.Close()
                $fs.Dispose()
                return
            } catch {
                $procs = @(Get-Process -Name 'BaoMiHua' -ErrorAction SilentlyContinue)
                if ($procs.Count -eq 0) { Start-Sleep -Milliseconds 250; continue }
                if ($WaitPid -gt 0) {
                    foreach ($pr in $procs) {
                        try { Stop-Process -Id $pr.Id -Force -ErrorAction SilentlyContinue } catch {}
                    }
                }
                Start-Sleep -Milliseconds 300
            }
        }
    }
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

Wait-HostExit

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

    # Phase 5: Relaunch BaoMiHua with updated plugin
    if ($Relaunch) {
        $vbs = Join-Path $ModRoot 'LaunchBaoMiHua.vbs'
        $psLauncher = Join-Path $ModRoot 'LaunchBaoMiHua.ps1'
        Write-UpdateLog "Relaunching BaoMiHua..."
        if (Test-Path -LiteralPath $vbs -PathType Leaf) {
            $argStr = "//nologo `"$vbs`""
            if (-not [string]::IsNullOrWhiteSpace($HostExe) -and (Test-Path -LiteralPath $HostExe -PathType Leaf)) {
                $argStr += " `"$HostExe`""
            }
            Start-Process -FilePath 'wscript.exe' -ArgumentList $argStr -WorkingDirectory $ModRoot | Out-Null
        } elseif (Test-Path -LiteralPath $psLauncher -PathType Leaf) {
            Start-Process -FilePath 'powershell.exe' -ArgumentList "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$psLauncher`"" -WorkingDirectory $ModRoot | Out-Null
        }
    }

    exit 0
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
        $vbs = Join-Path $ModRoot 'LaunchBaoMiHua.vbs'
        if (Test-Path -LiteralPath $vbs -PathType Leaf) {
            Start-Process -FilePath 'wscript.exe' -ArgumentList "//nologo `"$vbs`"" -WorkingDirectory $ModRoot | Out-Null
        }
    }
    exit 10
}
