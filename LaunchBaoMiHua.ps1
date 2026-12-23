param(
    [string]$ExePath = '',
    [switch]$ForceRestart,
    [switch]$Silent,
    [switch]$ResolveOnly,
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$ExtraArgs
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms

$ScriptDir = $PSScriptRoot
$PathCacheFile = Join-Path $ScriptDir 'baomihua_path.txt'

function Show-Msg([string]$Text, [string]$Title = 'BaoMiHua+ 启动器', [string]$Icon = 'Information') {
    $iconEnum = [System.Windows.Forms.MessageBoxIcon]::$Icon
    [void][System.Windows.Forms.MessageBox]::Show($Text, $Title, [System.Windows.Forms.MessageBoxButtons]::OK, $iconEnum)
}

function Normalize-ExeCandidate([string]$Raw) {
    if ([string]::IsNullOrWhiteSpace($Raw)) { return $null }
    $s = $Raw.Trim()
    # Strip trailing icon index like ",0"
    if ($s -match ',\s*-?\d+$') { $s = $s -replace ',\s*-?\d+$', '' }
    $s = $s.Trim('"', "'", ' ')
    if ([string]::IsNullOrWhiteSpace($s)) { return $null }

    if (Test-Path -LiteralPath $s -PathType Leaf) {
        if ([IO.Path]::GetFileName($s) -ieq 'BaoMiHua.exe') { return $s }
        $sibling = Join-Path (Split-Path -Parent $s) 'BaoMiHua.exe'
        if (Test-Path -LiteralPath $sibling -PathType Leaf) { return $sibling }
    } elseif (Test-Path -LiteralPath $s -PathType Container) {
        $child = Join-Path $s 'BaoMiHua.exe'
        if (Test-Path -LiteralPath $child -PathType Leaf) { return $child }
    }
    return $null
}

function Find-PluginDll {
    $candidates = @(
        (Join-Path $ScriptDir 'dist\BaoMiHuaPlus.dll'),
        (Join-Path $ScriptDir 'BaoMiHuaPlus.dll')
    )
    foreach ($c in $candidates) {
        if (Test-Path -LiteralPath $c -PathType Leaf) { return $c }
    }
    return $null
}

function Find-BaoMiHuaExe {
    # 1. Explicit argument (or drag-and-drop BaoMiHua.exe onto .cmd/.vbs)
    $hit = Normalize-ExeCandidate $ExePath
    if ($hit) { return $hit }

    # 2. Remembered user path
    if (Test-Path -LiteralPath $PathCacheFile -PathType Leaf) {
        try {
            $saved = (Get-Content -LiteralPath $PathCacheFile -Encoding UTF8 -Raw).Trim()
            $hit = Normalize-ExeCandidate $saved
            if ($hit) { return $hit }
        } catch {}
    }

    # 3. Direct registry Uninstall\BaoMiHua keys (HKCU, HKLM, WOW6432Node)
    $directRegPaths = @(
        'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\BaoMiHua',
        'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\BaoMiHua',
        'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\BaoMiHua'
    )
    foreach ($rp in $directRegPaths) {
        try {
            if (Test-Path $rp) {
                $p = Get-ItemProperty -Path $rp -ErrorAction SilentlyContinue
                foreach ($field in @($p.DisplayIcon, $p.InstallLocation, $p.UninstallString)) {
                    $hit = Normalize-ExeCandidate $field
                    if ($hit) { return $hit }
                }
            }
        } catch {}
    }

    # 4. Scan all Uninstall keys matching DisplayName
    $uninstallRoots = @(
        'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*',
        'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*',
        'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*'
    )
    foreach ($root in $uninstallRoots) {
        try {
            $items = Get-ItemProperty -Path $root -ErrorAction SilentlyContinue | Where-Object {
                $_.DisplayName -match '爆米花|BaoMiHua'
            }
            foreach ($p in $items) {
                foreach ($field in @($p.DisplayIcon, $p.InstallLocation, $p.UninstallString)) {
                    $hit = Normalize-ExeCandidate $field
                    if ($hit) { return $hit }
                }
            }
        } catch {}
    }

    # 5. Desktop & Start Menu shortcuts (.lnk)
    try {
        $wsh = New-Object -ComObject WScript.Shell
        $lnkDirs = @(
            [Environment]::GetFolderPath('Desktop'),
            [Environment]::GetFolderPath('CommonDesktopDirectory'),
            (Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'),
            (Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs')
        ) | Where-Object { $_ -and (Test-Path -LiteralPath $_) }

        foreach ($dir in $lnkDirs) {
            $lnks = Get-ChildItem -LiteralPath $dir -Filter '*.lnk' -Recurse -ErrorAction SilentlyContinue | Where-Object {
                $_.Name -match '爆米花|BaoMiHua'
            }
            foreach ($lnk in $lnks) {
                try {
                    $target = $wsh.CreateShortcut($lnk.FullName).TargetPath
                    $hit = Normalize-ExeCandidate $target
                    if ($hit) { return $hit }
                } catch {}
            }
        }
    } catch {}

    # 6. Common installation paths across all local fixed drives
    $subPaths = @(
        'Netease\BaoMiHua\BaoMiHua.exe',
        'Program Files\Netease\BaoMiHua\BaoMiHua.exe',
        'Program Files (x86)\Netease\BaoMiHua\BaoMiHua.exe',
        'BaoMiHua\BaoMiHua.exe'
    )
    try {
        $drives = [System.IO.DriveInfo]::GetDrives() | Where-Object { $_.DriveType -eq 'Fixed' -and $_.IsReady }
        foreach ($d in $drives) {
            foreach ($sp in $subPaths) {
                $candidate = Join-Path $d.RootDirectory.FullName $sp
                if (Test-Path -LiteralPath $candidate -PathType Leaf) { return $candidate }
            }
        }
    } catch {}

    foreach ($localCand in @(
        (Join-Path $env:LOCALAPPDATA 'Programs\BaoMiHua\BaoMiHua.exe'),
        (Join-Path $env:LOCALAPPDATA 'Netease\BaoMiHua\BaoMiHua.exe'),
        (Join-Path $env:LOCALAPPDATA 'BaoMiHua\BaoMiHua.exe')
    )) {
        if (Test-Path -LiteralPath $localCand -PathType Leaf) { return $localCand }
    }

    return $null
}

function Prompt-ForBaoMiHuaExe {
    $dlg = New-Object System.Windows.Forms.OpenFileDialog
    $dlg.Title = '未自动检测到网易爆米花，请选择 BaoMiHua.exe'
    $dlg.Filter = '网易爆米花 (BaoMiHua.exe)|BaoMiHua.exe|所有程序 (*.exe)|*.exe'
    $dlg.CheckFileExists = $true
    if ($dlg.ShowDialog() -eq [System.Windows.Forms.DialogResult]::OK) {
        return Normalize-ExeCandidate $dlg.FileName
    }
    return $null
}

function Test-ModLoadedInProcess($Proc) {
    try {
        foreach ($m in $Proc.Modules) {
            if ($m.ModuleName -ieq 'BaoMiHuaPlus.dll') { return $true }
        }
    } catch {}
    return $false
}

# --- Main ---
$pluginDll = Find-PluginDll
if (-not $pluginDll) {
    Show-Msg "未找到插件文件 BaoMiHuaPlus.dll。`n请确保 dist\BaoMiHuaPlus.dll 与启动脚本在同一目录下。" 'BaoMiHua+ 启动失败' 'Error'
    exit 1
}

$exe = Find-BaoMiHuaExe
if (-not $exe -and -not $ResolveOnly) {
    $exe = Prompt-ForBaoMiHuaExe
    if ($exe) {
        try { Set-Content -LiteralPath $PathCacheFile -Value $exe -Encoding UTF8 } catch {}
    }
}

if (-not $exe) {
    if (-not $ResolveOnly) {
        Show-Msg "未找到网易爆米花主程序（BaoMiHua.exe）。`n请确认已安装网易爆米花 PC 端，或将 BaoMiHua.exe 拖放到 LaunchBaoMiHua.cmd 上启动。" 'BaoMiHua+ 启动失败' 'Warning'
    }
    exit 2
}

if ($ResolveOnly) {
    Write-Output "PLUGIN=$pluginDll"
    Write-Output "EXE=$exe"
    exit 0
}

# Check if BaoMiHua is already running
$running = @(Get-Process -Name 'BaoMiHua' -ErrorAction SilentlyContinue)
if ($running.Count -gt 0) {
    $hasMod = $false
    foreach ($p in $running) {
        if (Test-ModLoadedInProcess $p) { $hasMod = $true; break }
    }

    if (-not $hasMod) {
        $shouldRestart = $ForceRestart.IsPresent
        if (-not $shouldRestart) {
            $ans = [System.Windows.Forms.MessageBox]::Show(
                "检测到网易爆米花当前正在以官方模式运行（未加载 BaoMiHua+ 插件）。`n`n是否立即重启网易爆米花以启用 BaoMiHua+ 插件？",
                'BaoMiHua+ 启动器',
                [System.Windows.Forms.MessageBoxButtons]::YesNo,
                [System.Windows.Forms.MessageBoxIcon]::Question
            )
            $shouldRestart = ($ans -eq [System.Windows.Forms.DialogResult]::Yes)
        }
        if (-not $shouldRestart) { exit 0 }

        foreach ($p in $running) {
            try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch {}
        }
        Start-Sleep -Milliseconds 600
    }
}

# Launch BaoMiHua.exe with DOTNET_STARTUP_HOOKS
$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = $exe
$psi.WorkingDirectory = Split-Path -Parent $exe
$psi.UseShellExecute = $false
$psi.EnvironmentVariables['DOTNET_STARTUP_HOOKS'] = $pluginDll

$argList = New-Object System.Collections.Generic.List[string]
if ($Silent) { $argList.Add('--silent') }
if ($ExtraArgs) {
    foreach ($a in $ExtraArgs) {
        if (-not [string]::IsNullOrWhiteSpace($a)) {
            if ($a -match '\s') { $argList.Add("`"$a`"") } else { $argList.Add($a) }
        }
    }
}
if ($argList.Count -gt 0) {
    $psi.Arguments = ($argList -join ' ')
}

[void][System.Diagnostics.Process]::Start($psi)
