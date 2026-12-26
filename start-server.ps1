#Requires -Version 5.1
<#
.SYNOPSIS
    Starts the whole Navislamia server in one run.

.DESCRIPTION
    The Game Server (DevConsole) is a CLIENT of the AuthServer/UploadServer: it
    connects to 127.0.0.1:4502 (auth) and 127.0.0.1:4616 (upload) at startup and
    crashes if nobody listens. Both servers also need PostgreSQL (Arcadia /
    Telecaster / auth) on 127.0.0.1:5432. This script:

      1. Checks that PostgreSQL listens and starts it if needed: the private one
         setup.ps1 installed, stopped again at the end, or the Windows service.
      2. Checks that no previous instance still holds the server ports.
      3. Builds AuthServer then DevConsole (both "dotnet run" are then started
         with --no-build: two simultaneous builds would fight over the obj/bin
         folders shared by the Game project).
      4. Starts the AuthServer (Auth 4502 + Upload 4616 stub) in its own window.
      5. Waits until it really listens on both ports.
      6. Starts the Game Server (DevConsole) in the current window.
      7. When DevConsole closes, stops the AuthServer (and its child processes).

    The .NET SDK setup.ps1 downloaded is used when the machine has no suitable one.

.PARAMETER Configuration
    Build configuration (Debug by default, or Release).

.PARAMETER Force
    Stops the processes already holding the server ports instead of giving up.

.PARAMETER SkipBuild
    Reuses the existing build without running "dotnet build" again.

.PARAMETER Watch
    Runs the Game Server under "dotnet watch" (Hot Reload): a change to a method
    body is applied to the running process on save, without restarting it — the
    client stays connected. A change Hot Reload cannot apply (signature, new
    field, enum member, startup code) restarts the Game Server automatically.
    The AuthServer is not watched. Debug only: Hot Reload does not apply to
    optimised code.

.EXAMPLE
    .\start-server.ps1
    .\start-server.ps1 -Configuration Release
    .\start-server.ps1 -Force
    .\start-server.ps1 -Watch
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',

    [switch]$Force,

    [switch]$SkipBuild,

    [switch]$Watch
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

if ($Watch -and $Configuration -ne 'Debug') {
    throw "-Watch needs -Configuration Debug: Hot Reload does not apply to optimised Release code."
}

# Server ports: auth (4502), client auth (4601), upload (4616) and game (4515).
$ServerPorts = 4502, 4601, 4616, 4515
$runtime = Join-Path $root '.runtime'
$privateData = Join-Path $runtime 'pgdata'
$settingsPath = "$root\DevConsole\appsettings.json"
if (-not (Test-Path -LiteralPath $settingsPath)) {
    throw 'The server is not configured: run .\setup.cmd first.'
}
$database = (Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json).Database
$DatabaseHost = if ($database.DataSource -and $database.DataSource -ne 'localhost') { $database.DataSource } else { '127.0.0.1' }
$DatabasePort = if ($database.Port) { [int]$database.Port } else { 5432 }

function Test-Port {
    param(
        [string]$TargetHost,
        [int]$Port
    )
    $client = New-Object System.Net.Sockets.TcpClient
    try {
        $client.Connect($TargetHost, $Port)
        return $true
    }
    catch {
        return $false
    }
    finally {
        $client.Close()
    }
}

function Wait-ForPort {
    param(
        [string]$TargetHost,
        [int]$Port,
        [int]$TimeoutSeconds = 90
    )
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        if (Test-Port -TargetHost $TargetHost -Port $Port) {
            return $true
        }
        Start-Sleep -Milliseconds 500
    }
    return $false
}

function Stop-ProcessTree {
    # /T also stops the application child process started by "dotnet run".
    # Redirecting a native executable's stderr turns every line into an ErrorRecord
    # under PowerShell 5.1, which becomes a terminating error with
    # $ErrorActionPreference = 'Stop'. The preference is relaxed for the call.
    param([int]$ProcessId)
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { taskkill /PID $ProcessId /T /F 2>$null | Out-Null } catch { }
    finally { $ErrorActionPreference = $previous }
}

function Invoke-PrivateDatabase {
    # A hidden console of its own: Ctrl+C in this window must not reach PostgreSQL. Only pg_ctl itself is waited
    # for: "Start-Process -Wait" would also wait for the server it leaves behind.
    param([string]$Arguments)
    $process = Start-Process -FilePath "$runtime\postgres\bin\pg_ctl.exe" -ArgumentList $Arguments -WindowStyle Hidden -PassThru
    $null = $process.Handle   # without it, PowerShell 5.1 loses the exit code
    $process.WaitForExit()
    return $process.ExitCode
}

function Use-DotnetSdk {
    if (Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue) {
        $previous = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        Push-Location $root
        try { & dotnet --version 2>$null | Out-Null } finally { Pop-Location; $ErrorActionPreference = $previous }
        if ($LASTEXITCODE -eq 0) { return }
    }
    if (-not (Test-Path -LiteralPath "$runtime\dotnet\dotnet.exe")) {
        throw 'The .NET SDK of global.json is missing: run .\setup.cmd first.'
    }
    $env:DOTNET_ROOT = "$runtime\dotnet"
    $env:PATH = "$runtime\dotnet;$env:PATH"
}

function Start-DatabaseService {
    # The PostgreSQL service starts manually: after a Windows restart it is not
    # running and both servers start with an unreachable database (the AuthServer
    # then refuses every login).
    $services = @(Get-Service -Name 'postgresql*' -ErrorAction SilentlyContinue |
        Where-Object { $_.StartType -ne 'Disabled' })
    if ($services.Count -eq 0) {
        throw "PostgreSQL does not listen on $DatabasePort and no enabled 'postgresql*' service was found. Start PostgreSQL manually."
    }

    # The machine may host several versions: the most recent enabled one is used.
    $service = $services |
        Sort-Object { [int][regex]::Match($_.Name, '(\d+)$').Groups[1].Value } -Descending |
        Select-Object -First 1

    Write-Host "==> Starting the PostgreSQL service '$($service.Name)'..." -ForegroundColor Cyan
    try {
        Start-Service -Name $service.Name
    }
    catch {
        # Start-Service fails without administrator rights: the command is run again elevated.
        Write-Host '    Administrator rights needed, elevating (UAC)...' -ForegroundColor Yellow
        $elevated = Start-Process -FilePath 'powershell' `
            -ArgumentList @('-NoProfile', '-Command', "Start-Service -Name '$($service.Name)'") `
            -Verb RunAs -PassThru -Wait
        if ($elevated.ExitCode -ne 0) {
            throw "Could not start the service '$($service.Name)' (code $($elevated.ExitCode))."
        }
    }

    if (-not (Wait-ForPort -TargetHost '127.0.0.1' -Port $DatabasePort -TimeoutSeconds 60)) {
        throw "The service '$($service.Name)' started but nothing listens on $DatabasePort."
    }
}

function Assert-PortsFree {
    $busy = @()
    foreach ($port in $ServerPorts) {
        if (Test-Port -TargetHost '127.0.0.1' -Port $port) {
            $busy += $port
        }
    }
    if ($busy.Count -eq 0) {
        return
    }

    $owners = @(Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue |
        Where-Object { $_.LocalPort -in $busy } |
        Select-Object -ExpandProperty OwningProcess -Unique)

    if (-not $Force) {
        $details = foreach ($owner in $owners) {
            $name = (Get-Process -Id $owner -ErrorAction SilentlyContinue).ProcessName
            "PID $owner ($name)"
        }
        throw ("Ports $($busy -join ', ') are already used by $($details -join ', ') " +
            '— a previous instance is still running. Close it, or run again with -Force.')
    }

    Write-Host "==> Stopping the previous instance on ports $($busy -join ', ')..." -ForegroundColor Yellow
    foreach ($owner in $owners) {
        Stop-ProcessTree -ProcessId $owner
    }
    foreach ($port in $busy) {
        $deadline = (Get-Date).AddSeconds(15)
        while ((Test-Port -TargetHost '127.0.0.1' -Port $port) -and (Get-Date) -lt $deadline) {
            Start-Sleep -Milliseconds 250
        }
        if (Test-Port -TargetHost '127.0.0.1' -Port $port) {
            throw "Port $port is still busy after stopping the previous instance."
        }
    }
}

function Clear-StaleSourceLink {
    # An editor's build lists its *.sourcelink.json among the outputs. The builds of this script do without that
    # file, so MSBuild deletes it, and warns (MSB3061) at every build while a hung compiler keeps it open. A file
    # that cannot be deleted is taken off the list instead: nothing reads it.
    foreach ($list in Get-ChildItem -Path "$root\*\obj\$Configuration\*\*.FileListAbsolute.txt" -ErrorAction SilentlyContinue) {
        $lines = [IO.File]::ReadAllLines($list.FullName)
        $kept = @($lines | Where-Object {
            if (-not $_.EndsWith('.sourcelink.json')) { return $true }
            try { [IO.File]::Delete($_) } catch { }
            return $false
        })
        if ($kept.Count -ne $lines.Count) {
            [IO.File]::WriteAllLines($list.FullName, [string[]]$kept)
        }
    }
}

Use-DotnetSdk
Assert-PortsFree

Write-Host '==> Checking PostgreSQL...' -ForegroundColor Cyan
$privateStarted = $false
if (Test-Port -TargetHost $DatabaseHost -Port $DatabasePort) {
    Write-Host "    PostgreSQL already listens on $DatabasePort." -ForegroundColor DarkGray
}
elseif ($DatabaseHost -ne '127.0.0.1') {
    throw "PostgreSQL does not answer on ${DatabaseHost}:$DatabasePort."
}
elseif (Test-Path -LiteralPath "$privateData\PG_VERSION") {
    New-Item -ItemType Directory -Force "$runtime\logs" | Out-Null
    $code = Invoke-PrivateDatabase "start -D `"$privateData`" -l `"$runtime\logs\postgres.log`" -w -t 60 -s"
    if ($code -ne 0) {
        throw "The private PostgreSQL did not start (code $code), see $runtime\logs\postgres.log."
    }
    $privateStarted = $true
    Write-Host "    Private PostgreSQL started on $DatabasePort." -ForegroundColor DarkGray
}
else {
    Start-DatabaseService
}

# The shared compiler server (VBCSCompiler) outlives the build that started it, an editor's included. One that
# hangs keeps Game.sourcelink.json open, and every later build fails with "being used by another process". The
# builds of this script, dotnet watch's included, read these two as MSBuild properties and do without either.
$buildVariables = @{ UseSharedCompilation = 'false'; EnableSourceLink = 'false' }
$previousVariables = @{}
foreach ($name in $buildVariables.Keys) {
    $previousVariables[$name] = [Environment]::GetEnvironmentVariable($name)
    [Environment]::SetEnvironmentVariable($name, $buildVariables[$name])
}

$authProcess = $null
try {
    if (-not $SkipBuild) {
        Write-Host '==> Building (AuthServer then DevConsole)...' -ForegroundColor Cyan
        Clear-StaleSourceLink
        foreach ($project in @("$root\AuthServer\AuthServer.csproj", "$root\DevConsole\DevConsole.csproj")) {
            # /clp:ErrorsOnly: the projects produce ~160 known warnings that would drown
            # a real build error at startup. -tl:off: the terminal logger, the default in a
            # console, does not know ErrorsOnly and shows them all the same.
            dotnet build $project -c $Configuration --nologo -v quiet -tl:off /clp:ErrorsOnly
            if ($LASTEXITCODE -ne 0) {
                throw "The build of '$project' failed (code $LASTEXITCODE)."
            }
        }
    }

    Write-Host '==> Starting the AuthServer (Auth 4502 / Upload 4616 stub)...' -ForegroundColor Cyan
    # Start-Process does not quote its arguments: the repository path contains a space
    # ("Rappelz Kiff"), so without explicit quotes dotnet receives "A:\Rappelz" and
    # answers that it is not a valid project file — the AuthServer never started.
    $authProcess = Start-Process -FilePath 'dotnet' `
        -ArgumentList "run --project `"$root\AuthServer\AuthServer.csproj`" -c $Configuration --no-build" `
        -PassThru

    Write-Host '==> Waiting for the AuthServer to listen on 4502 and 4616...' -ForegroundColor Cyan
    foreach ($port in 4502, 4616) {
        if (-not (Wait-ForPort -TargetHost '127.0.0.1' -Port $port)) {
            if ($authProcess.HasExited) {
                throw "The AuthServer stopped (code $($authProcess.ExitCode)) without listening on $port. Check the AuthServer window."
            }
            throw "The AuthServer does not listen on $port (timeout). Check the AuthServer window."
        }
    }

    Write-Host '==> AuthServer ready. Starting the Game Server (DevConsole)...' -ForegroundColor Green
    Push-Location "$root\DevConsole"
    try {
        if ($Watch) {
            # Without this variable, dotnet watch stops and waits for a key press on every change
            # Hot Reload cannot apply; with it, it restarts the Game Server.
            $previousRestart = $env:DOTNET_WATCH_RESTART_ON_RUDE_EDIT
            $env:DOTNET_WATCH_RESTART_ON_RUDE_EDIT = '1'
            try {
                Write-Host '==> Hot Reload on: save a .cs file to apply it (Ctrl+C to stop).' -ForegroundColor Green
                dotnet watch run -c $Configuration
            }
            finally {
                $env:DOTNET_WATCH_RESTART_ON_RUDE_EDIT = $previousRestart
            }
        }
        else {
            dotnet run -c $Configuration --no-build
        }
    }
    finally {
        Pop-Location
    }
}
finally {
    foreach ($name in $previousVariables.Keys) {
        [Environment]::SetEnvironmentVariable($name, $previousVariables[$name])
    }
    if ($authProcess -and -not $authProcess.HasExited) {
        Write-Host '==> Stopping the AuthServer...' -ForegroundColor Cyan
        Stop-ProcessTree -ProcessId $authProcess.Id
    }
    if ($privateStarted) {
        Write-Host '==> Stopping the private PostgreSQL...' -ForegroundColor Cyan
        $null = Invoke-PrivateDatabase "stop -D `"$privateData`" -m fast -w -t 60 -s"
    }
}
