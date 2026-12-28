param(
    [string]$ExePath = '',
    [switch]$ForceRestart,
    [switch]$AfterUpdate,
    [switch]$Silent,
    [switch]$ResolveOnly,
    [switch]$CheckUpdate,
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$ExtraArgs
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.IO.Compression.FileSystem

$ScriptDir = $PSScriptRoot
$PathCacheFile = Join-Path $ScriptDir 'baomihua_path.txt'
$UpdateStateFile = Join-Path $ScriptDir 'update_state.json'
$PendingUpdateFile = Join-Path $ScriptDir 'update_staging\pending_update.json'
$ApplyUpdateScript = Join-Path $ScriptDir 'ApplyUpdate.ps1'
$UpdateRecoveryFile = Join-Path $ScriptDir 'update_backup\recovery_required.txt'
$RepoOwner = 'BestBcz'
$RepoName = 'BaoMiHuaPlus'

function Show-Msg([string]$Text, [string]$Title = 'BaoMiHua+ 启动器', [string]$Icon = 'Information') {
    $iconEnum = [System.Windows.Forms.MessageBoxIcon]::$Icon
    [void][System.Windows.Forms.MessageBox]::Show($Text, $Title, [System.Windows.Forms.MessageBoxButtons]::OK, $iconEnum)
}

function Normalize-ExeCandidate([string]$Raw) {
    if ([string]::IsNullOrWhiteSpace($Raw)) { return $null }
    $s = $Raw.Trim()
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

function Get-LocalPluginVersion([string]$DllPath) {
    try {
        if (-not [string]::IsNullOrWhiteSpace($DllPath) -and (Test-Path -LiteralPath $DllPath -PathType Leaf)) {
            $vi = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($DllPath)
            $pv = [string]$vi.ProductVersion
            if (-not [string]::IsNullOrWhiteSpace($pv)) {
                $clean = ($pv -split '[+\s]')[0].Trim().TrimStart('v', 'V')
                if ($clean -match '^\d+\.\d+\.\d+') { return $clean }
            }
            $fv = [string]$vi.FileVersion
            if ($fv -match '^(\d+\.\d+\.\d+)') { return $Matches[1] }
        }
    } catch {}
    return '0.0.0'
}

function Compare-SemVer([string]$A, [string]$B) {
    $pa = ($A.Trim().TrimStart('v', 'V') -split '[-+]')[0] -split '\.'
    $pb = ($B.Trim().TrimStart('v', 'V') -split '[-+]')[0] -split '\.'
    for ($i = 0; $i -lt 3; $i++) {
        $va = if ($i -lt $pa.Count -and $pa[$i] -match '^\d+$') { [int]$pa[$i] } else { 0 }
        $vb = if ($i -lt $pb.Count -and $pb[$i] -match '^\d+$') { [int]$pb[$i] } else { 0 }
        if ($va -ne $vb) { return $va.CompareTo($vb) }
    }
    # GitHub's latest stable release supersedes a local RC with the same version.
    $aPre = ($A -split '\+')[0].Contains('-')
    $bPre = ($B -split '\+')[0].Contains('-')
    if ($aPre -ne $bPre) { return $bPre.CompareTo($aPre) }
    return 0
}

function Stop-ForUpdateFailure([int]$Code, [string]$Detail = '') {
    $log = Join-Path $ScriptDir 'BaoMiHuaPlus_update.log'
    $message = switch ($Code) {
        10 { '更新失败，已回滚。重新启动即可使用旧版本。' }
        12 { "更新或回滚未完成，请先检查备份和日志。若存在恢复标记，请在确认文件已恢复后再移除：$UpdateRecoveryFile" }
        default { "未能应用更新（退出码 $Code）。$Detail" }
    }
    try { Add-Content -LiteralPath $log -Encoding UTF8 -Value "Launcher stopped: $message" } catch {}
    if (-not $Silent) { Show-Msg "$message`n日志：$log" 'BaoMiHua+ 更新异常' 'Warning' }
    exit $Code
}

function Invoke-PendingUpdateIfPresent {
    if (-not (Test-Path -LiteralPath $PendingUpdateFile -PathType Leaf)) { return }
    if (-not (Test-Path -LiteralPath $ApplyUpdateScript -PathType Leaf)) {
        Stop-ForUpdateFailure 3 '缺少 ApplyUpdate.ps1。'
    }
    try {
        $running = @(Get-Process -Name 'BaoMiHua' -ErrorAction SilentlyContinue)
        if ($running.Count -gt 0) { return }
        & $ApplyUpdateScript -ModRoot $ScriptDir -Quiet
        $code = $LASTEXITCODE
    } catch { Stop-ForUpdateFailure 12 $_.Exception.Message }
    if ($code -ne 0) { Stop-ForUpdateFailure $code }
}

function Get-ConfiguredMirrorPrefix {
    $cfgPath = Join-Path $ScriptDir 'config.json'
    if (-not (Test-Path -LiteralPath $cfgPath -PathType Leaf)) { return '' }
    try {
        $cfg = Get-Content -LiteralPath $cfgPath -Encoding UTF8 -Raw | ConvertFrom-Json
        $m = [string]$cfg.UpdateMirrorPrefix
        if (-not [string]::IsNullOrWhiteSpace($m)) {
            $m = $m.Trim()
            if (-not $m.EndsWith('/')) { $m += '/' }
            if ($m -match '^https://') { return $m }
        }
    } catch {}
    return ''
}

function Invoke-StandaloneUpdateCheck {
    try { [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12 } catch {}
    $dll = Find-PluginDll
    $curVer = Get-LocalPluginVersion $dll
    $mirror = Get-ConfiguredMirrorPrefix
    $headers = @{
        'User-Agent' = "BaoMiHuaPlus/$curVer"
        'Accept'     = 'application/vnd.github+json'
    }

    $tag = ''
    $releaseUrl = "https://github.com/$RepoOwner/$RepoName/releases"
    $notes = ''
    $assetName = ''
    $assetUrl = ''
    $expectedSha = ''
    $manifestUrl = ''
    $checksumUrl = ''

    $apiUrl = "https://api.github.com/repos/$RepoOwner/$RepoName/releases/latest"
    try {
        $rel = Invoke-RestMethod -Uri $apiUrl -Headers $headers -TimeoutSec 18 -Method Get
        $tag = [string]$rel.tag_name
        if ($rel.html_url) { $releaseUrl = [string]$rel.html_url }
        if ($rel.body) { $notes = [string]$rel.body }
        foreach ($a in @($rel.assets)) {
            $an = [string]$a.name
            $au = [string]$a.browser_download_url
            if ($an -ieq 'update-manifest.json') { $manifestUrl = $au }
            elseif ($an -match '\.zip\.sha256$') { $checksumUrl = $au }
            elseif ($an -match '\.zip$' -and ([string]::IsNullOrEmpty($assetName) -or $an -like 'BaoMiHuaPlus-*')) {
                $assetName = $an
                $assetUrl = $au
                if ($a.digest -and ([string]$a.digest) -match '^sha256:([a-fA-F0-9]{64})$') {
                    $expectedSha = $Matches[1].ToLowerInvariant()
                }
            }
        }
    } catch {
        # Rate-limit or API error fallback: probe web redirect HEAD /releases/latest
        try {
            $req = [System.Net.HttpWebRequest]::Create("https://github.com/$RepoOwner/$RepoName/releases/latest")
            $req.Method = 'HEAD'
            $req.AllowAutoRedirect = $false
            $req.Timeout = 15000
            $req.UserAgent = "BaoMiHuaPlus/$curVer"
            $resp = $req.GetResponse()
            $loc = $resp.Headers['Location']
            $resp.Close()
            if ($loc -match '/releases/tag/([^/?#]+)$') {
                $tag = [Uri]::UnescapeDataString($Matches[1])
                $releaseUrl = "https://github.com/$RepoOwner/$RepoName/releases/tag/$tag"
                $manifestUrl = "https://github.com/$RepoOwner/$RepoName/releases/download/$tag/update-manifest.json"
            }
        } catch {
            Show-Msg "检查更新失败，请检查网络或代理设置。`n`n错误信息：$($_.Exception.Message)" 'BaoMiHua+ 检查更新' 'Warning'
            return
        }
    }

    if ([string]::IsNullOrWhiteSpace($tag)) {
        Show-Msg "未检测到已发布的 Release 版本。`n可手动访问：$releaseUrl" 'BaoMiHua+ 检查更新' 'Information'
        return
    }

    $remoteVer = $tag.TrimStart('v', 'V')
    if ((Compare-SemVer $remoteVer $curVer) -le 0) {
        Show-Msg "当前插件已是最新版本（v$curVer）。" 'BaoMiHua+ 检查更新' 'Information'
        return
    }

    if (-not [string]::IsNullOrEmpty($manifestUrl)) {
        try {
            $mUrl = if ($mirror) { $mirror + $manifestUrl } else { $manifestUrl }
            $mObj = Invoke-RestMethod -Uri $mUrl -Headers @{ 'User-Agent' = "BaoMiHuaPlus/$curVer" } -TimeoutSec 15
            if ([string]::IsNullOrEmpty($assetName) -and $mObj.assetName) {
                $assetName = [string]$mObj.assetName
                $assetUrl = "https://github.com/$RepoOwner/$RepoName/releases/download/$tag/$assetName"
            }
            if ([string]::IsNullOrEmpty($expectedSha) -and $mObj.sha256) {
                $expectedSha = ([string]$mObj.sha256).ToLowerInvariant()
            }
        } catch {}
    }

    if ([string]::IsNullOrEmpty($expectedSha) -and -not [string]::IsNullOrEmpty($checksumUrl)) {
        try {
            $cUrl = if ($mirror) { $mirror + $checksumUrl } else { $checksumUrl }
            $cText = Invoke-RestMethod -Uri $cUrl -Headers @{ 'User-Agent' = "BaoMiHuaPlus/$curVer" } -TimeoutSec 15
            if (([string]$cText) -match '([a-fA-F0-9]{64})') {
                $expectedSha = $Matches[1].ToLowerInvariant()
            }
        } catch {}
    }

    $summaryNotes = if ($notes.Length -gt 400) { $notes.Substring(0, 400) + '...' } else { $notes }
    $canAuto = (-not [string]::IsNullOrEmpty($assetUrl)) -and ($expectedSha -match '^[a-f0-9]{64}$')

    if (-not $canAuto) {
        $ans = [System.Windows.Forms.MessageBox]::Show(
            "发现新版本 v$remoteVer（当前 v$curVer），但该版本缺少 SHA-256 校验包。`n`n是否打开 GitHub 发布页手动下载？",
            'BaoMiHua+ 发现新版本',
            [System.Windows.Forms.MessageBoxButtons]::YesNo,
            [System.Windows.Forms.MessageBoxIcon]::Information
        )
        if ($ans -eq [System.Windows.Forms.DialogResult]::Yes) {
            Start-Process $releaseUrl | Out-Null
        }
        return
    }

    $prompt = "发现 BaoMiHua+ 新版本：v$remoteVer（当前 v$curVer）`n`n$summaryNotes`n`n是否立即下载、校验 SHA-256 并自动更新？（保留个人配置，更新失败自动回滚）"
    $go = [System.Windows.Forms.MessageBox]::Show(
        $prompt,
        'BaoMiHua+ 发现新版本',
        [System.Windows.Forms.MessageBoxButtons]::YesNo,
        [System.Windows.Forms.MessageBoxIcon]::Question
    )
    if ($go -ne [System.Windows.Forms.DialogResult]::Yes) { return }

    $stagingDir = Join-Path $ScriptDir 'update_staging'
    $zipPath = Join-Path $stagingDir 'package.zip'
    $payloadDir = Join-Path $stagingDir 'payload'
    if (Test-Path -LiteralPath $stagingDir) { Remove-Item -LiteralPath $stagingDir -Recurse -Force -ErrorAction SilentlyContinue }
    New-Item -ItemType Directory -Path $stagingDir -Force | Out-Null

    $dlCandidates = @()
    if ($mirror) { $dlCandidates += ($mirror + $assetUrl) }
    $dlCandidates += $assetUrl

    $okDl = $false
    $lastErr = ''
    foreach ($u in $dlCandidates) {
        try {
            Invoke-WebRequest -Uri $u -OutFile $zipPath -Headers @{ 'User-Agent' = "BaoMiHuaPlus/$curVer" } -TimeoutSec 120 -UseBasicParsing
            $okDl = $true
            break
        } catch {
            $lastErr = $_.Exception.Message
        }
    }
    if (-not $okDl) {
        Show-Msg "下载安装包失败：$lastErr`n`n可前往手动下载：$releaseUrl" 'BaoMiHua+ 更新失败' 'Error'
        return
    }

    $actualSha = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualSha -ne $expectedSha) {
        Remove-Item -LiteralPath $zipPath -Force -ErrorAction SilentlyContinue
        Show-Msg "安装包 SHA-256 校验失败，已自动删除，请前往发布页手动核验。" 'BaoMiHua+ 校验失败' 'Error'
        return
    }

    [System.IO.Compression.ZipFile]::ExtractToDirectory($zipPath, $payloadDir)
    $effPayload = $payloadDir
    if (-not (Test-Path -LiteralPath (Join-Path $effPayload 'dist\BaoMiHuaPlus.dll'))) {
        $sub = @(Get-ChildItem -LiteralPath $payloadDir -Directory)
        if ($sub.Count -eq 1 -and (Test-Path -LiteralPath (Join-Path $sub[0].FullName 'dist\BaoMiHuaPlus.dll'))) {
            $effPayload = $sub[0].FullName
        }
    }

    if (-not (Test-Path -LiteralPath (Join-Path $effPayload 'dist\BaoMiHuaPlus.dll'))) {
        Show-Msg "压缩包内容不完整，未找到 dist\BaoMiHuaPlus.dll。" 'BaoMiHua+ 更新失败' 'Error'
        return
    }

    $pendingObj = [ordered]@{
        Format = 1
        TargetVersion = $remoteVer
        FromVersion = $curVer
        Sha256 = $actualSha
        AssetName = $assetName
        PayloadDir = $effPayload
        StagedAtUnixMs = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
    }
    [System.IO.File]::WriteAllText($PendingUpdateFile, ($pendingObj | ConvertTo-Json -Depth 4), (New-Object System.Text.UTF8Encoding($false)))
    Remove-Item -LiteralPath $zipPath -Force -ErrorAction SilentlyContinue

    # Stop running BaoMiHua if any
    $running = @(Get-Process -Name 'BaoMiHua' -ErrorAction SilentlyContinue)
    $wasRunning = ($running.Count -gt 0)
    $waitPid = if ($wasRunning) { $running[0].Id } else { 0 }
    if ($wasRunning) {
        foreach ($p in $running) {
            try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch {}
        }
        Start-Sleep -Milliseconds 600
    }

    $applySource = Join-Path $effPayload 'ApplyUpdate.ps1'
    if (-not (Test-Path -LiteralPath $applySource)) { $applySource = $ApplyUpdateScript }
    $runner = Join-Path $stagingDir 'run_apply.ps1'
    Copy-Item -LiteralPath $applySource -Destination $runner -Force

    & $runner -ModRoot $ScriptDir -WaitPid $waitPid -Quiet
    if ($LASTEXITCODE -ne 0) { Stop-ForUpdateFailure $LASTEXITCODE }
    if ($LASTEXITCODE -eq 0) {
        $ansOpen = [System.Windows.Forms.MessageBox]::Show(
            "BaoMiHua+ 已成功更新至 v$remoteVer！`n`n是否立即启动网易爆米花？",
            'BaoMiHua+ 更新完成',
            [System.Windows.Forms.MessageBoxButtons]::YesNo,
            [System.Windows.Forms.MessageBoxIcon]::Information
        )
        if ($ansOpen -eq [System.Windows.Forms.DialogResult]::Yes) {
            $vbs = Join-Path $ScriptDir 'LaunchBaoMiHua.vbs'
            if (Test-Path -LiteralPath $vbs) {
                Start-Process 'wscript.exe' -ArgumentList "//nologo `"$vbs`"" -WorkingDirectory $ScriptDir | Out-Null
            }
        }
    }
}

function Find-BaoMiHuaExe {
    $hit = Normalize-ExeCandidate $ExePath
    if ($hit) { return $hit }

    if (Test-Path -LiteralPath $PathCacheFile -PathType Leaf) {
        try {
            $saved = (Get-Content -LiteralPath $PathCacheFile -Encoding UTF8 -Raw).Trim()
            $hit = Normalize-ExeCandidate $saved
            if ($hit) { return $hit }
        } catch {}
    }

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

function Test-LastRunHadCriticalPatchBreak([string]$CurrentPluginVer) {
    if (-not (Test-Path -LiteralPath $UpdateStateFile -PathType Leaf)) { return $false }
    try {
        $st = Get-Content -LiteralPath $UpdateStateFile -Encoding UTF8 -Raw | ConvertFrom-Json
        if ($st.LastPluginVersion -eq $CurrentPluginVer -and [int]$st.LastPatchFailureCount -gt 0) {
            foreach ($f in @($st.LastPatchFailures)) {
                if (([string]$f) -match 'settings_ui|update_banner') { return $true }
            }
        }
    } catch {}
    return $false
}

# --- Main ---
if (-not $ResolveOnly -and (Test-Path -LiteralPath $UpdateRecoveryFile)) {
    Stop-ForUpdateFailure 12
}
if ($CheckUpdate) {
    Invoke-StandaloneUpdateCheck
    exit 0
}

# 0. Apply any pre-downloaded staged update BEFORE BaoMiHua.exe locks the DLLs (0ms when none)
if (-not $ResolveOnly -and -not $AfterUpdate) {
    Invoke-PendingUpdateIfPresent
    # Another updater can claim the pending manifest after our initial check.
    if (Test-Path -LiteralPath $UpdateRecoveryFile) { Stop-ForUpdateFailure 12 }
}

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

# Safety fallback: if last run broke critical UI patches (e.g. after BaoMiHua major upgrade), offer update check before launch
$curPluginVer = Get-LocalPluginVersion $pluginDll
if (-not $AfterUpdate -and -not $Silent -and (Test-LastRunHadCriticalPatchBreak $curPluginVer)) {
    $ansFix = [System.Windows.Forms.MessageBox]::Show(
        "检测到上次运行时部分界面补丁加载失败（可能是网易爆米花刚刚更新了大版本）。`n`n是否先检查 BaoMiHua+ 插件更新？选择「否」将直接启动爆米花。",
        'BaoMiHua+ 兼容性提醒',
        [System.Windows.Forms.MessageBoxButtons]::YesNo,
        [System.Windows.Forms.MessageBoxIcon]::Warning
    )
    if ($ansFix -eq [System.Windows.Forms.DialogResult]::Yes) {
        Invoke-StandaloneUpdateCheck
        exit 0
    }
}

# Check if BaoMiHua is already running
$running = @(Get-Process -Name 'BaoMiHua' -ErrorAction SilentlyContinue)
if ($running.Count -gt 0) {
    if ($AfterUpdate) { throw "Another BaoMiHua process is already running." }
    $hasMod = $false
    foreach ($p in $running) {
        if (Test-ModLoadedInProcess $p) { $hasMod = $true; break }
    }

    if (-not $hasMod -or $ForceRestart) {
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

# The file picker or restart confirmation may have been open during an update.
if (Test-Path -LiteralPath $UpdateRecoveryFile) { Stop-ForUpdateFailure 12 }
$started = [System.Diagnostics.Process]::Start($psi)
if ($AfterUpdate) {
    if (-not $started) { throw 'Client process was not created.' }
    if ($started.WaitForExit(1500)) { throw "Client exited immediately ($($started.ExitCode))." }
    $entry = "[{0}] Restarted BaoMiHua PID={1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $started.Id
    try { Add-Content -LiteralPath (Join-Path $ScriptDir 'BaoMiHuaPlus_update.log') -Value $entry -Encoding UTF8 } catch {}
    exit 0
}
