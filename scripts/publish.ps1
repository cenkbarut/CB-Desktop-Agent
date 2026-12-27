param(
    [string]$Version = "1.2.0"
)
$ErrorActionPreference = "Stop"

$dotnet = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"
if (-not (Test-Path $dotnet)) { $dotnet = "dotnet" }

$verParts = $Version.Split('.')
$shortVer = if ($verParts.Length -ge 2) { "$($verParts[0]).$($verParts[1])" } else { $Version }
$distRoot = Join-Path $PSScriptRoot "..\dist\CB Desktop Agent v$shortVer"
$appOut = Join-Path $distRoot "App"

if (Test-Path $appOut) { Remove-Item -Recurse -Force $appOut }
New-Item -ItemType Directory -Force -Path $appOut | Out-Null

# Generate matching localized dist documentation before packaging
$distDocsScript = Join-Path $PSScriptRoot "generate_dist_docs.py"
if (Test-Path $distDocsScript) {
    $py = Get-Command python -ErrorAction SilentlyContinue
    if ($py) { & python $distDocsScript }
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
    & $iscc "/DMyAppVersion=$Version" "/DMyShortVersion=$shortVer" (Join-Path $PSScriptRoot "installer.iss")
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
} else {
    Write-Warning "Inno Setup (ISCC.exe) not found; skipped CBDesktopAgent_Setup.exe compilation."
}
