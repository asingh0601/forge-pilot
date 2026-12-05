<#
.SYNOPSIS
    Builds and runs ForgePilot.Tests.

.DESCRIPTION
    The suite targets net472, like everything else in this solution, so it runs
    under vstest.console rather than `dotnet test`. vstest does not find the
    xunit adapter on its own for a .NET Framework test assembly — the adapter
    ships in the NuGet package's build folder and is not copied to the output —
    so the path has to be passed explicitly. That one detail is the whole
    reason this script exists; without it the run reports
    "No test is available", which reads like an empty suite rather than a
    missing adapter.

.EXAMPLE
    .\assets\run-tests.ps1
    .\assets\run-tests.ps1 -Configuration Debug
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$testProject = Join-Path $repoRoot 'src\ForgePilot.Tests\ForgePilot.Tests.csproj'
$testAssembly = Join-Path $repoRoot "src\ForgePilot.Tests\bin\$Configuration\net472\ForgePilot.Tests.dll"

# MSBuild from the newest Visual Studio installation that has one.
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path $vswhere)) {
    throw "vswhere.exe not found at $vswhere. Visual Studio 2017 or later is required."
}

$vsPath = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -property installationPath
if (-not $vsPath) {
    throw 'No Visual Studio installation with MSBuild was found.'
}

$msbuild = Join-Path $vsPath 'MSBuild\Current\Bin\MSBuild.exe'
$vstest = Join-Path $vsPath 'Common7\IDE\Extensions\TestPlatform\vstest.console.exe'

foreach ($tool in @($msbuild, $vstest)) {
    if (-not (Test-Path $tool)) { throw "Not found: $tool" }
}

Write-Host "Building $Configuration..." -ForegroundColor Cyan
& $msbuild $testProject -v:m -nologo -t:Restore,Build -p:Configuration=$Configuration
if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE." }

# The adapter lives in the package, not the output directory. Resolve the
# version from the restored package folder rather than hard-coding it, so a
# version bump in the csproj does not silently break the run.
$adapterRoot = Join-Path $env:USERPROFILE '.nuget\packages\xunit.runner.visualstudio'
if (-not (Test-Path $adapterRoot)) {
    throw "xunit.runner.visualstudio is not in the NuGet cache at $adapterRoot. Restore first."
}

$adapter = Get-ChildItem $adapterRoot -Directory |
    Sort-Object Name -Descending |
    ForEach-Object { Join-Path $_.FullName 'build\net462' } |
    Where-Object { Test-Path $_ } |
    Select-Object -First 1

if (-not $adapter) {
    throw "No net462 adapter found under $adapterRoot."
}

Write-Host "Running tests with adapter $adapter" -ForegroundColor Cyan
& $vstest $testAssembly "/TestAdapterPath:$adapter" "/Logger:console;verbosity=minimal"

exit $LASTEXITCODE
