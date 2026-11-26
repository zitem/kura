<#
.SYNOPSIS
    Tests and builds kura as a native executable, then installs it for the current user.

.EXAMPLE
    ./scripts/install.ps1              # build and copy kura.exe to %LOCALAPPDATA%\Programs\kura
.EXAMPLE
    ./scripts/install.ps1 -AddToPath   # ...and add that folder to the user PATH (once)
#>
param(
    [string]$Destination = (Join-Path $env:LOCALAPPDATA 'Programs\kura'),
    [string]$Runtime = $(if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'win-arm64' } else { 'win-x64' }),
    [switch]$AddToPath,
    [switch]$SkipTests
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$out = Join-Path $repo 'artifacts\publish'

# scoop's dotnet-sdk pins MSBuildSDKsPath to a versioned folder; a terminal opened before an SDK update keeps the old one.
if ($env:MSBuildSDKsPath -and -not (Test-Path $env:MSBuildSDKsPath)) {
    throw "MSBuildSDKsPath points to a missing SDK ($env:MSBuildSDKsPath). Open a new terminal and run this again."
}

if (-not $SkipTests) {
    dotnet test (Join-Path $repo 'tests\Kura.Tests') -c Release
    if ($LASTEXITCODE) { throw 'Tests failed; nothing was installed.' }
}
dotnet publish (Join-Path $repo 'src\Kura.Cli') -c Release -r $Runtime -o $out
if ($LASTEXITCODE) { throw 'Build failed; nothing was installed.' }

New-Item -ItemType Directory -Force $Destination | Out-Null
Copy-Item (Join-Path $out 'kura.exe') $Destination -Force
$exe = Join-Path $Destination 'kura.exe'
Write-Host "Installed $exe ($(& $exe --version))"

$userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
$onPath = ($userPath -split ';') -contains $Destination
if ($AddToPath -and -not $onPath) {
    [Environment]::SetEnvironmentVariable('Path', ($userPath.TrimEnd(';') + ';' + $Destination), 'User')
    Write-Host "Added $Destination to the user PATH. Open a new terminal to use 'kura'."
}
elseif (-not $onPath) {
    Write-Host "Not on PATH yet. Run with -AddToPath, or call $exe directly."
}
