#Requires -Version 5.1
<#
.SYNOPSIS
    Starts the whole Navislamia server in one run.

.DESCRIPTION
    The Game Server (DevConsole) is a CLIENT of the AuthServer/UploadServer: it
    connects to 127.0.0.1:4502 (auth) and 127.0.0.1:4616 (upload) at startup and
    crashes if nobody listens. Both servers also need PostgreSQL (Arcadia /
    Telecaster / auth) on 127.0.0.1:5432. This script:

      1. Checks that PostgreSQL listens and starts the service if needed.
      2. Checks that no previous instance still holds the server ports.
      3. Builds AuthServer then DevConsole (both "dotnet run" are then started
         with --no-build: two simultaneous builds would fight over the obj/bin
         folders shared by the Game project).
      4. Starts the AuthServer (Auth 4502 + Upload 4616 stub) in its own window.
      5. Waits until it really listens on both ports.
      6. Starts the Game Server (DevConsole) in the current window.
      7. When DevConsole closes, stops the AuthServer (and its child processes).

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
$DatabasePort = 5432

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

Write-Host '==> Checking PostgreSQL...' -ForegroundColor Cyan
if (Test-Port -TargetHost '127.0.0.1' -Port $DatabasePort) {
    Write-Host "    PostgreSQL already listens on $DatabasePort." -ForegroundColor DarkGray
}
else {
    Start-DatabaseService
}

Assert-PortsFree

if (-not $SkipBuild) {
    Write-Host '==> Building (AuthServer then DevConsole)...' -ForegroundColor Cyan
    foreach ($project in @("$root\AuthServer\AuthServer.csproj", "$root\DevConsole\DevConsole.csproj")) {
        # /clp:ErrorsOnly: the projects produce ~160 known warnings that would drown
        # a real build error at startup.
        dotnet build $project -c $Configuration --nologo -v quiet /clp:ErrorsOnly
        if ($LASTEXITCODE -ne 0) {
            throw "The build of '$project' failed (code $LASTEXITCODE)."
        }
    }
}

$authProcess = $null
try {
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
    if ($authProcess -and -not $authProcess.HasExited) {
        Write-Host '==> Stopping the AuthServer...' -ForegroundColor Cyan
        Stop-ProcessTree -ProcessId $authProcess.Id
    }
}
