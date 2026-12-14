# Builds WarframeFeed.exe into .\dist with an installed .NET SDK (8 or later).
# NuGet packages go to a temporary folder that is removed afterwards, so nothing is left in your user profile.
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$dist = Join-Path $here 'dist'
$tmp  = Join-Path $here '.build-tmp'

$env:NUGET_PACKAGES = Join-Path $tmp 'nuget'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:MSBUILDDISABLENODEREUSE = '1'

# a running feed holds the exe open
$exe = Join-Path $dist 'WarframeFeed.exe'
if (Test-Path $exe) { Start-Process $exe -ArgumentList stop -Wait; Start-Sleep -Milliseconds 500 }
Get-Process WarframeFeed -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe } | Stop-Process -Force

try {
    dotnet publish (Join-Path $here 'feed\WarframeFeed.csproj') -c Release -o $dist -p:UseSharedCompilation=false `
        "-p:BaseIntermediateOutputPath=$tmp\obj\" "-p:BaseOutputPath=$tmp\bin\" --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }
} finally {
    dotnet build-server shutdown 2>&1 | Out-Null
    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
}
Get-ChildItem $dist -Filter *.pdb | Remove-Item -Force
Write-Host "Built: $exe" -ForegroundColor Green
