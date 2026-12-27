param(
    [string]$Configuration = "Release"
)
$ErrorActionPreference = "Stop"

$dotnet = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"
if (-not (Test-Path $dotnet)) { $dotnet = "dotnet" }

Write-Host "=== Building CB Desktop Agent ($Configuration | x64) ===" -ForegroundColor Cyan
& $dotnet build CBDesktopAgent.sln -c $Configuration /p:Platform=x64
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "=== Running Unit & Real Windows Integration Tests ===" -ForegroundColor Cyan
& $dotnet test src\CBDesktopAgent.Tests\CBDesktopAgent.Tests.csproj -c $Configuration /p:Platform=x64 --no-build --logger "console;verbosity=normal"
exit $LASTEXITCODE
