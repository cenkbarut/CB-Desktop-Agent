param(
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version = "2.3.4"
)
$ErrorActionPreference = "Stop"

$dotnet = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"
if (-not (Test-Path $dotnet)) { $dotnet = "dotnet" }

$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$distRoot = Join-Path $repoRoot "dist\CB Desktop Agent v$Version"
$appOut = Join-Path $distRoot "App"

foreach ($path in @((Join-Path $repoRoot 'dist'), $distRoot, $appOut)) {
    if ((Test-Path -LiteralPath $path) -and ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Release output must not be a reparse point: $path"
    }
}
if (Test-Path -LiteralPath $appOut) {
    if ((Resolve-Path -LiteralPath $appOut).Path -ne $appOut) { throw "Unexpected publish path: $appOut" }
    Remove-Item -LiteralPath $appOut -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $appOut | Out-Null

# Generate matching localized dist documentation before packaging
$distDocsScript = Join-Path $PSScriptRoot "generate_dist_docs.py"
if (Test-Path $distDocsScript) {
    $py = Get-Command python -ErrorAction SilentlyContinue
    if (!$py) { throw 'Python is required to generate distribution documentation.' }
    & python $distDocsScript --version $Version
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

Write-Host "=== Publishing Self-Contained win-x64 Release (CBDesktopAgent.exe v$Version) ===" -ForegroundColor Cyan
& $dotnet publish src\CBDesktopAgent.App\CBDesktopAgent.App.csproj `
    -c Release `
    -r win-x64 `
    --self-contained true `
    /p:Platform=x64 `
    /p:PublishSingleFile=false `
    /p:IncludeNativeLibrariesForSelfExtract=true `
    /p:DebugType=none `
    /p:DebugSymbols=false `
    /p:Version=$Version `
    -o $appOut

if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$exePath = Join-Path $appOut "CBDesktopAgent.exe"
if (-not (Test-Path $exePath)) { throw "CBDesktopAgent.exe not found at $exePath" }

$vi = (Get-Item $exePath).VersionInfo
Write-Host "Published: $exePath" -ForegroundColor Green
Write-Host "  ProductName:    $($vi.ProductName)"
Write-Host "  FileVersion:    $($vi.FileVersion)"
Write-Host "  CompanyName:    $($vi.CompanyName)"
Write-Host "  FileDescription:$($vi.FileDescription)"
Write-Host "  LegalCopyright: $($vi.LegalCopyright)"

# Build Inno Setup installer if ISCC is installed
$isccCandidates = @(
    (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"),
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe"
)
$iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if ($iscc) {
    Write-Host "=== Building Windows Installer (CBDesktopAgent_Setup.exe v$Version) ===" -ForegroundColor Cyan
    & $iscc "/DMyAppVersion=$Version" "/DMyShortVersion=$Version" (Join-Path $PSScriptRoot "installer.iss")
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
} else {
    throw 'Inno Setup (ISCC.exe) is required to build the installer.'
}

# Generate SHA256SUMS.txt for reproducible integrity verification
$shaLines = @()
$setupPath = Join-Path $distRoot "CBDesktopAgent_Setup.exe"
if (!(Test-Path -LiteralPath $setupPath)) { throw "Installer not found: $setupPath" }
$h = (Get-FileHash -LiteralPath $setupPath -Algorithm SHA256).Hash.ToLowerInvariant()
$shaLines += "$h  CBDesktopAgent_Setup.exe"
if (Test-Path $exePath) {
    $h = (Get-FileHash -Path $exePath -Algorithm SHA256).Hash.ToLowerInvariant()
    $shaLines += "$h  App/CBDesktopAgent.exe"
}
$shaPath = Join-Path $distRoot "SHA256SUMS.txt"
Set-Content -LiteralPath $shaPath -Value $shaLines -Encoding ascii
Write-Host "SHA-256 manifest written: $shaPath" -ForegroundColor Green
Get-Content $shaPath
