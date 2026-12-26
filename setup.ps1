#Requires -Version 5.1
# Installs and configures the Navislamia server on Windows. Double-click setup.cmd, or run: .\setup.ps1 --help
#
# This script only finds the .NET SDK (C# included), or downloads it into .runtime\dotnet without administrator rights.
# Everything else, the same on Windows, Linux and macOS, is done by tools/Setup.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$localDotnet = Join-Path $root '.runtime\dotnet'

function Test-DotnetSdk {
    # "dotnet --version" fails when no installed SDK satisfies global.json.
    if (-not (Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue)) { return $false }
    # A native program that writes to stderr must not stop the script.
    $ErrorActionPreference = 'Continue'
    & dotnet --version 2>$null | Out-Null
    return $LASTEXITCODE -eq 0
}

function Use-LocalDotnet {
    $env:DOTNET_ROOT = $localDotnet
    $env:PATH = "$localDotnet;$env:PATH"
}

function Install-DotnetSdk {
    $wanted = (Get-Content -LiteralPath (Join-Path $root 'global.json') -Raw | ConvertFrom-Json).sdk.version
    $channel = ($wanted -split '\.')[0..1] -join '.'
    Write-Host "==> Downloading the .NET $channel SDK (C# included) from Microsoft" -ForegroundColor Cyan
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    # The progress bar of Windows PowerShell makes a download several times slower.
    $ProgressPreference = 'SilentlyContinue'
    $installer = Join-Path ([IO.Path]::GetTempPath()) "dotnet-install-$PID.ps1"
    try {
        Invoke-WebRequest -UseBasicParsing -Uri 'https://dot.net/v1/dotnet-install.ps1' -OutFile $installer
        # A process of its own: the machine's policy may refuse script files, and its "exit" must not end this one.
        $shell = (Get-Process -Id $PID).Path
        & $shell -NoProfile -ExecutionPolicy Bypass -File $installer -Channel $channel -InstallDir $localDotnet -NoPath
        if ($LASTEXITCODE -ne 0) { throw "The installation of the .NET SDK failed (code $LASTEXITCODE)." }
    }
    finally {
        Remove-Item -LiteralPath $installer -ErrorAction SilentlyContinue
    }
}

$code = 1
Push-Location $root
try {
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_NOLOGO = '1'
    # No build server left behind: it would hold .runtime for a quarter of an hour.
    $env:MSBUILDDISABLENODEREUSE = '1'
    $env:UseSharedCompilation = 'false'
    if (-not (Test-DotnetSdk)) {
        Use-LocalDotnet
        if (-not (Test-DotnetSdk)) {
            Install-DotnetSdk
            if (-not (Test-DotnetSdk)) { throw 'The .NET SDK was installed but does not run.' }
        }
    }

    & dotnet run --project (Join-Path $root 'tools\Setup') -c Release -- @args
    $code = $LASTEXITCODE
}
catch {
    Write-Host "ERROR: $($_.Exception.Message)" -ForegroundColor Red
}
finally {
    Pop-Location
}
exit $code
