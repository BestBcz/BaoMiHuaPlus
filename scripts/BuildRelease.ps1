param(
    [string]$DotnetExe = '',
    [string]$SupportedBaoMiHua = '1.2.6',
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

$ModRoot = Split-Path -Parent $PSScriptRoot
$Csproj = Join-Path $ModRoot 'src\BaoMiHuaPlus\BaoMiHuaPlus.csproj'

if (-not (Test-Path -LiteralPath $Csproj -PathType Leaf)) {
    throw "Project file not found: $Csproj"
}

[xml]$projXml = Get-Content -LiteralPath $Csproj -Encoding UTF8
$version = [string]$projXml.Project.PropertyGroup.Version
if ([string]::IsNullOrWhiteSpace($version)) { $version = '1.1.0' }
$version = $version.Trim().TrimStart('v', 'V')

if (-not $SkipBuild) {
    if ([string]::IsNullOrWhiteSpace($DotnetExe)) {
        if (Test-Path 'D:\BaoMiHua_RE\tools\dotnet\dotnet.exe') {
            $DotnetExe = 'D:\BaoMiHua_RE\tools\dotnet\dotnet.exe'
        } else {
            $DotnetExe = 'dotnet'
        }
    }
    $env:NUGET_PACKAGES = Join-Path $ModRoot 'nuget'
    if (Test-Path 'D:\BaoMiHua_RE\tools\home') { $env:DOTNET_CLI_HOME = 'D:\BaoMiHua_RE\tools\home' }
    if (Test-Path 'D:\BaoMiHua_RE\tools\tmp') {
        $env:TEMP = 'D:\BaoMiHua_RE\tools\tmp'
        $env:TMP = 'D:\BaoMiHua_RE\tools\tmp'
    }

    Write-Host "[1/3] Building BaoMiHuaPlus v$version (Release)..."
    & $DotnetExe build $Csproj -c Release
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }
}

$zipName = "BaoMiHuaPlus-v$version-bmh$SupportedBaoMiHua.zip"
$zipPath = Join-Path $ModRoot $zipName
$shaPath = "$zipPath.sha256"
$manifestPath = Join-Path $ModRoot 'update-manifest.json'

$stageDir = Join-Path $ModRoot "release_stage_tmp_$PID"
if (Test-Path -LiteralPath $stageDir) { Remove-Item -LiteralPath $stageDir -Recurse -Force }
New-Item -ItemType Directory -Path (Join-Path $stageDir 'dist') -Force | Out-Null

$rootFiles = @(
    'LaunchBaoMiHua.ps1',
    'LaunchBaoMiHua.vbs',
    'LaunchBaoMiHua.cmd',
    'ApplyUpdate.ps1',
    'ShortcutManager.ps1',
    'Install.cmd',
    'Uninstall.cmd',
    'CheckUpdate.cmd',
    'CreateDesktopShortcut.vbs',
    'README.md',
    'LICENSE'
)
foreach ($rf in $rootFiles) {
    $src = Join-Path $ModRoot $rf
    if (-not (Test-Path -LiteralPath $src -PathType Leaf)) {
        throw "Required release file missing: $src"
    }
    Copy-Item -LiteralPath $src -Destination (Join-Path $stageDir $rf) -Force
}

foreach ($df in @('BaoMiHuaPlus.dll', '0Harmony.dll')) {
    $src = Join-Path $ModRoot "dist\$df"
    if (-not (Test-Path -LiteralPath $src -PathType Leaf)) {
        throw "Required built binary missing: $src"
    }
    Copy-Item -LiteralPath $src -Destination (Join-Path $stageDir "dist\$df") -Force
}

if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
Write-Host "[2/3] Packaging $zipName..."
[System.IO.Compression.ZipFile]::CreateFromDirectory($stageDir, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)
Remove-Item -LiteralPath $stageDir -Recurse -Force

$sha256 = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
[System.IO.File]::WriteAllText($shaPath, "$sha256  $zipName`n", (New-Object System.Text.UTF8Encoding($false)))

$supportedArr = @($SupportedBaoMiHua -split '[,;\s]+' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
$manifest = [ordered]@{
    version = $version
    tag = "v$version"
    assetName = $zipName
    sha256 = $sha256
    supportedBaoMiHuaVersions = $supportedArr
    builtAtUtc = (Get-Date).ToUniversalTime().ToString('o')
}
[System.IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 4), (New-Object System.Text.UTF8Encoding($false)))

$sizeBytes = (Get-Item -LiteralPath $zipPath).Length
Write-Host "[3/3] Release artifacts ready:"
Write-Host "  ZIP      : $zipPath ($sizeBytes bytes)"
Write-Host "  SHA-256  : $sha256 ($shaPath)"
Write-Host "  MANIFEST : $manifestPath"
