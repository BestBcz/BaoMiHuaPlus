#requires -Version 5.1
# Runs only against a new temporary installation. No network, host or desktop required.
param([string]$WorkRoot = (Join-Path $PSScriptRoot 'bin'))
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$work = [IO.Path]::GetFullPath($WorkRoot)
$name = '更新 测试 ' + [guid]::NewGuid().ToString('N')
$root = Join-Path $work $name
if (Test-Path -LiteralPath $root) { throw "Already exists: $root" }

function Check([bool]$Condition, [string]$Description) {
    if (-not $Condition) { throw "FAIL $Description" }
    Write-Output "PASS $Description"
}

function New-Stage([string]$Folder, [string]$Version) {
    $staging = Join-Path $Folder 'update_staging'
    $payload = Join-Path $staging 'payload'
    [void][IO.Directory]::CreateDirectory((Join-Path $payload 'dist'))
    [IO.File]::WriteAllText((Join-Path $payload 'config.json'), 'do not install')
    [IO.File]::WriteAllText((Join-Path $payload 'additional.txt'), 'added')
    [IO.File]::WriteAllText((Join-Path $payload 'dist\BaoMiHuaPlus.dll'), $Version)
    $pending = @{ PayloadDir = $payload; TargetVersion = $Version } | ConvertTo-Json
    [IO.File]::WriteAllText((Join-Path $staging 'pending_update.json'), $pending)
}

try {
    [void][IO.Directory]::CreateDirectory((Join-Path $root 'dist'))
    $updater = Join-Path $root 'ApplyUpdate.ps1'
    $launcher = Join-Path $root 'LaunchBaoMiHua.ps1'
    [IO.File]::Copy((Join-Path $repo 'ApplyUpdate.ps1'), $updater)
    [IO.File]::Copy((Join-Path $repo 'LaunchBaoMiHua.ps1'), $launcher)
    $config = Join-Path $root 'config.json'
    $dll = Join-Path $root 'dist\BaoMiHuaPlus.dll'
    $added = Join-Path $root 'additional.txt'
    $pending = Join-Path $root 'update_staging\pending_update.json'
    $backupRoot = Join-Path $root 'update_backup'
    $marker = Join-Path $backupRoot 'recovery_required.txt'
    $log = Join-Path $root 'BaoMiHuaPlus_update.log'
    $placeholder = Join-Path $root 'BaoMiHua.exe'
    [IO.File]::WriteAllText($placeholder, 'non-executable test placeholder')
    [IO.File]::WriteAllText($dll, 'original')
    [IO.File]::WriteAllText($config, 'user preferences')

    New-Stage $root '1.0.0'
    $protected = @('config.json.corrupt.001.bak', 'config.json.002.tmp')
    foreach ($file in $protected) {
        [IO.File]::WriteAllText((Join-Path $root $file), 'user data')
        [IO.File]::WriteAllText((Join-Path $root "update_staging\payload\$file"), 'package data')
    }
    & $updater -ModRoot $root -Quiet
    Check ($LASTEXITCODE -eq 0 -and [IO.File]::ReadAllText($dll) -eq '1.0.0' -and [IO.File]::Exists($added)) 'installed replacement and new file'
    $backup = Get-ChildItem -LiteralPath $backupRoot -Directory | Select-Object -First 1
    $plan = [IO.File]::ReadAllText((Join-Path $backup.FullName 'recovery_plan.json')) | ConvertFrom-Json
    Check ($plan.Count -eq 2 -and $plan[0].Path -eq 'additional.txt' -and -not $plan[0].HadOriginal -and
        $plan[1].Path -eq 'dist\BaoMiHuaPlus.dll' -and $plan[1].HadOriginal) 'recovery plan distinguishes new and existing files'
    Check ([IO.File]::ReadAllText((Join-Path $backup.FullName 'dist\BaoMiHuaPlus.dll')) -eq 'original' -and
        [IO.File]::ReadAllText($config) -eq 'user preferences' -and -not [IO.File]::Exists($pending) -and
        -not [IO.File]::Exists($marker)) 'backed up original and preserved preferences'
    foreach ($file in $protected) {
        Check ([IO.File]::ReadAllText((Join-Path $root $file)) -eq 'user data') "preserved $file"
    }

    # Force a real sharing violation on the last source after previous files have been installed.
    [IO.File]::Delete($added)
    New-Stage $root '2.0.0'
    $lastSource = Join-Path $root 'update_staging\payload\z-last.txt'
    $lock = [IO.File]::Open($lastSource, 'CreateNew', 'Write', 'None')
    try {
        & $updater -ModRoot $root -Quiet
        $code = $LASTEXITCODE
    } finally { $lock.Dispose() }
    Check ($code -eq 10 -and [IO.File]::ReadAllText($log).Contains('Rollback completed (2 change(s) reverted)')) 'copy failed after two changes and rollback completed'
    Check ([IO.File]::ReadAllText($dll) -eq '1.0.0' -and -not [IO.File]::Exists($added) -and
        [IO.File]::ReadAllText($config) -eq 'user preferences') 'restored replacement, removed new file, preserved preferences'
    $failed = @(Get-ChildItem -LiteralPath $backupRoot -Recurse -File -Filter 'failed_update.json')
    Check ($failed.Count -eq 1 -and -not [IO.File]::Exists($pending) -and -not [IO.File]::Exists($marker)) 'quarantined failed update'
    & $updater -ModRoot $root -Quiet
    Check ($LASTEXITCODE -eq 0 -and [IO.File]::ReadAllText($dll) -eq '1.0.0' -and -not [IO.File]::Exists($added)) 'second invocation did not retry failed package'

    # A manifest outside the designated payload tree must never be applied or cleaned up.
    $outside = @{ PayloadDir = $root; TargetVersion = '2.0.0' } | ConvertTo-Json
    [IO.File]::WriteAllText($pending, $outside)
    & $updater -ModRoot $root -Quiet
    Check ($LASTEXITCODE -eq 2 -and -not [IO.File]::Exists($pending) -and [IO.File]::Exists($config)) 'refused unrelated payload directory'

    # Do not interact with a live instance during the launcher's process check.
    if (-not (Get-Process -Name 'BaoMiHua' -ErrorAction SilentlyContinue)) {
        [IO.File]::WriteAllText($pending, '{')
        & $launcher -Silent -ExePath $placeholder
        Check ($LASTEXITCODE -eq 1 -and -not [IO.File]::Exists($pending)) 'launcher propagated invalid manifest exit code'

        # Simulate a concurrent updater claiming the manifest after initial startup checks.
        $claim = @'
param($ModRoot, [switch]$Quiet)
[IO.File]::WriteAllText((Join-Path $ModRoot 'update_backup\recovery_required.txt'), 'in progress')
[IO.File]::Delete((Join-Path $ModRoot 'update_staging\pending_update.json'))
exit 0
'@
        [IO.File]::WriteAllText($pending, '{}')
        [IO.File]::WriteAllText($updater, $claim)
        try {
            & $launcher -Silent -ExePath $placeholder
            Check ($LASTEXITCODE -eq 12 -and [IO.File]::Exists($marker) -and -not [IO.File]::Exists($pending)) 'launcher rechecked recovery marker after pending update'
        } finally {
            [IO.File]::Copy((Join-Path $repo 'ApplyUpdate.ps1'), $updater, $true)
            [IO.File]::Delete($marker)
        }
    }

    # Hold the final destination open during replacement. In one case let it
    # proceed but block removal of the recovery marker, in the other prevent
    # rollback from removing an earlier addition.
    $blocked = Join-Path $root 'z-last.txt'
    [IO.File]::WriteAllText($blocked, 'last original')
    foreach ($lockPath in @($marker, $added)) {
        New-Stage $root '3.0.0'
        $destinationLock = [IO.File]::Open($blocked, 'Open', 'Read', 'Read')
        $held = $null
        $worker = [PowerShell]::Create()
        try {
            [void]$worker.AddCommand($updater).AddParameter('ModRoot', $root).AddParameter('Quiet')
            $operation = $worker.BeginInvoke()
            while (-not $operation.IsCompleted -and -not [IO.File]::Exists($added)) { Start-Sleep -Milliseconds 20 }
            $held = [IO.File]::Open($lockPath, 'Open', 'Read', 'Read')
            if ($lockPath -eq $marker) { $destinationLock.Dispose() }
            [void]$worker.EndInvoke($operation)
            $code = $worker.Runspace.SessionStateProxy.GetVariable('LASTEXITCODE')
        } finally {
            if ($held) { $held.Dispose() }
            $destinationLock.Dispose()
            $worker.Dispose()
        }
        $failedDir = [IO.File]::ReadAllText($marker)
        Check ($code -eq 12 -and [IO.File]::Exists((Join-Path $failedDir 'failed_update.json')) -and
            -not [IO.File]::Exists((Join-Path $failedDir 'installed_update.json')) -and
            -not [IO.File]::Exists($pending)) "quarantined incomplete recovery with locked $(Split-Path -Leaf $lockPath)"
        if ($lockPath -eq $marker) {
            Check (-not [IO.File]::Exists($added) -and [IO.File]::ReadAllText($blocked) -eq 'last original' -and
                [IO.File]::ReadAllText($dll) -eq '1.0.0') 'restored files when unable to delete recovery marker'
            [IO.File]::Delete($marker)
        }
    }
    Check ([IO.File]::Exists($added) -and [IO.File]::ReadAllText($dll) -eq '1.0.0' -and
        [IO.File]::ReadAllText($log).Contains('Rollback incomplete:')) 'other files recovered despite locked addition'

    New-Stage $root '4.0.0'
    & $updater -ModRoot $root -Quiet
    Check ($LASTEXITCODE -eq 12 -and [IO.File]::Exists($pending) -and [IO.File]::ReadAllText($dll) -eq '1.0.0') 'recovery marker blocked a new update'
    & $launcher -Silent -AfterUpdate -ExePath $placeholder
    Check ($LASTEXITCODE -eq 12 -and [IO.File]::ReadAllText($log).Contains('Launcher stopped:')) 'launcher stopped on incomplete recovery'
} finally {
    if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($root)) -ieq $work.TrimEnd('\') -and
        [IO.Path]::GetFileName($root) -ceq $name -and [IO.Directory]::Exists($root)) {
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
