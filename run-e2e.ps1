#Requires -Version 5.1
<#
.SYNOPSIS
    Plays the end-to-end scenarios: a real AuthServer, a real DevConsole and a private PostgreSQL, through the 7.3 protocol.

.DESCRIPTION
    Everything is built and run under data/e2e (git-ignored), on ports of its own: the suite never touches the
    developer's databases and runs beside a started server. The logs of the run stay in data/e2e.

.PARAMETER Filter
    A dotnet test filter, for example "DuelTests" or "FullyQualifiedName~Party". Everything runs without it.

.PARAMETER NoBuild
    Reuses the last build.

.PARAMETER Coverage
    Also measures the lines of the servers the scenarios run, into data/e2e/coverage/e2e.xml. Installs the
    dotnet-coverage tool under data/e2e/tools the first time.

.EXAMPLE
    .\run-e2e.ps1
    .\run-e2e.ps1 DuelTests
    .\run-e2e.ps1 -Coverage
#>
[CmdletBinding()]
param([string]$Filter, [switch]$NoBuild, [switch]$Coverage)

$root = $PSScriptRoot
# Paths from the root: the coverage tool takes the whole command as one string and loses the quotes around a space.
$arguments = @('test', 'E2ETests\E2ETests.csproj', '-c', 'Release', '--artifacts-path', 'data\e2e\artifacts')
if ($Filter) { $arguments += @('--filter', $Filter) }
if ($NoBuild) { $arguments += '--no-build' }
if (-not $Coverage) {
    Push-Location $root
    try { & dotnet @arguments } finally { Pop-Location }
    exit $LASTEXITCODE
}

$tool = "$root\data\e2e\tools\dotnet-coverage.exe"
if (-not (Test-Path $tool)) {
    & dotnet tool install dotnet-coverage --tool-path (Split-Path $tool)
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

New-Item -ItemType Directory -Force "$root\data\e2e\coverage" | Out-Null
# The suite stops its servers by force: it asks this tool for a snapshot just before.
$env:E2E_COVERAGE_TOOL = $tool
Push-Location $root
try {
    $command = 'dotnet ' + ($arguments -join ' ')
    & $tool collect -id navislamia-e2e -s "$root\E2ETests\coverage.settings.xml" -f cobertura `
        -o "$root\data\e2e\coverage\rest.xml" $command
    exit $LASTEXITCODE
}
finally {
    $env:E2E_COVERAGE_TOOL = $null
    Pop-Location
}
