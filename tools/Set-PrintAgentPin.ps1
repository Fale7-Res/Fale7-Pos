<#
.SYNOPSIS
  Gives the print agents on THIS PC the right PIN of the print user, safely, and starts them.

.DESCRIPTION
  Owner, 2026-12-09. The call-center PC was stopped for 14 hours because its print agents held an old PIN. This puts
  the right one in place without anyone editing files or re-running Setup:

    1. asks for the print user's PIN twice (typed hidden; never shown, logged or sent to anyone),
    2. tries it on the server ONCE; it is saved only if it logs in as a user that holds print_agent and nothing else
       (so the owner's own PIN is refused by this tool and never ends up in a print agent's file),
    3. writes it where Setup writes it (C:\ProgramData\Falah\PrintAgent\<route>\appsettings.local.json, locked to the
       system and administrators) for every print agent installed on this PC,
    4. starts those services.

  A wrong PIN changes nothing and is tried once only, so it cannot stop this PC again.
  Run it on the PC whose printers are stopped (double-click Set-PrintAgentPin.cmd; it asks for administrator rights).
#>
[CmdletBinding()]
param(
    [string] $ConfigRoot = (Join-Path $env:ProgramData 'Falah\PrintAgent'),
    [string] $ServerUrl = '',
    [switch] $SkipServices,
    [switch] $Elevated
)
$ErrorActionPreference = 'Stop'

function Read-ServerError($err) {
    try { $r = $err.Exception.Response; if ($r) { $sr = New-Object IO.StreamReader($r.GetResponseStream()); return $sr.ReadToEnd() } } catch { }
    return $err.Exception.Message
}

function Read-HiddenPin($prompt) {
    $secure = Read-Host $prompt -AsSecureString
    $ptr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try { return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr) } finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr) }
}

# One login attempt. Returns @{ Ok; Message } and logs the session out again.
function Test-PrintUserPin([string] $Url, [string] $Pin) {
    try {
        $login = Invoke-RestMethod -Method Post -Uri "$Url/api/auth/login-by-pin" -ContentType 'application/json' `
            -Body (@{ pin = $Pin } | ConvertTo-Json) -TimeoutSec 30
    }
    catch {
        $status = 0; try { $status = [int]$_.Exception.Response.StatusCode } catch { }
        if ($status -eq 401) { return @{ Ok = $false; Message = 'The server did not accept this PIN. Nothing was saved. It was tried once only.' } }
        if ($status -eq 429) { return @{ Ok = $false; Message = 'The server has stopped this PC for too many wrong PINs. Release it first (Release-LockedMachine on the server), then run this again.' } }
        return @{ Ok = $false; Message = "Could not reach the server at $Url ($(Read-ServerError $_))" }
    }
    try { Invoke-RestMethod -Method Post -Uri "$Url/api/auth/logout" -Headers @{ Authorization = "Bearer $($login.token)" } -TimeoutSec 15 | Out-Null } catch { }
    $permissions = @($login.permissions | ForEach-Object { "$_".Trim().ToLowerInvariant() } | Where-Object { $_ })
    if ($permissions.Count -ne 1 -or $permissions[0] -ne 'print_agent') {
        return @{ Ok = $false; Message = "This PIN belongs to '$($login.name)', who is not the print user (print_agent only). Nothing was saved. Use the print user's PIN." }
    }
    return @{ Ok = $true; Message = "Accepted: $($login.name)" }
}

function Save-AgentPin([string] $Folder, [string] $Pin) {
    $file = Join-Path $Folder 'appsettings.local.json'
    [IO.File]::WriteAllText($file, (@{ Pin = $Pin } | ConvertTo-Json), (New-Object Text.UTF8Encoding($false)))
    & icacls.exe $file /inheritance:r /grant:r '*S-1-5-18:F' '*S-1-5-32-544:F' | Out-Null
}

function Invoke-Main {
    $isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $isAdmin -and -not $SkipServices) {
        Write-Host 'Asking for administrator rights...'
        Start-Process powershell.exe -Verb RunAs -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-Elevated')
        return
    }

    $folders = @(Get-ChildItem -LiteralPath $ConfigRoot -Directory -ErrorAction SilentlyContinue | Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'appsettings.json') })
    if ($folders.Count -eq 0) { throw "No print agent is installed on this PC (nothing under $ConfigRoot)." }
    Write-Host ''
    Write-Host 'Print agents on this PC:'
    $folders | ForEach-Object { Write-Host "  - $($_.Name)" }

    if (-not $ServerUrl) {
        $ServerUrl = $folders | ForEach-Object { (Get-Content -LiteralPath (Join-Path $_.FullName 'appsettings.json') -Raw -Encoding UTF8 | ConvertFrom-Json).ServerBaseAddress } |
            Where-Object { $_ } | Select-Object -First 1
    }
    if (-not $ServerUrl) { throw 'The server address is not in the agents settings. Re-run Setup on this PC.' }
    $ServerUrl = $ServerUrl.TrimEnd('/')
    Write-Host "Server: $ServerUrl"
    Write-Host ''

    $pin = Read-HiddenPin 'PIN of the PRINT user (typing is hidden)'
    $again = Read-HiddenPin 'Type it again'
    if ($pin -ne $again) { $pin = $null; $again = $null; throw 'The two PINs are different. Nothing was done.' }
    $again = $null
    if ($pin -notmatch '^\d{4,8}$') { $pin = $null; throw 'A PIN is 4 to 8 digits. Nothing was done.' }

    # Stop the agents first so none of them asks the server while this PC is being checked.
    if (-not $SkipServices) {
        foreach ($f in $folders) {
            $svc = Get-Service -Name "FalahPrintAgent-$($f.Name)" -ErrorAction SilentlyContinue
            if ($svc -and $svc.Status -ne 'Stopped') { Stop-Service -Name $svc.Name -Force -ErrorAction SilentlyContinue }
        }
    }

    $check = Test-PrintUserPin $ServerUrl $pin
    if (-not $check.Ok) { $pin = $null; throw $check.Message }
    Write-Host $check.Message

    foreach ($f in $folders) { Save-AgentPin $f.FullName $pin; Write-Host "Saved for: $($f.Name)" }

    # A machine-wide variable would override the files; keep it in step when someone set one.
    if (-not $SkipServices -and [Environment]::GetEnvironmentVariable('FALAH_PRINT_AGENT_PIN', 'Machine')) {
        [Environment]::SetEnvironmentVariable('FALAH_PRINT_AGENT_PIN', $pin, 'Machine')
        Write-Host 'Updated the machine-wide print PIN variable too.'
    }
    $pin = $null

    if (-not $SkipServices) {
        foreach ($f in $folders) {
            $name = "FalahPrintAgent-$($f.Name)"
            if (Get-Service -Name $name -ErrorAction SilentlyContinue) { Start-Service -Name $name; Write-Host "Started: $name" }
            else { Write-Host "No service named $name on this PC (run Setup for it)." }
        }
    }
    Write-Host "`nDone. Make an order and check the paper comes out."
}

if ($MyInvocation.InvocationName -ne '.') {
    try { Invoke-Main }
    catch { Write-Host "`nSTOPPED: $($_.Exception.Message)" -ForegroundColor Red }
    # The administrator window closes by itself; keep it open so the result can be read.
    if ($Elevated) { Read-Host "`nPress Enter to close" | Out-Null }
}
