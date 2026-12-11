<#
.SYNOPSIS
  Switches on the cash drawer for the receipt printer on THIS PC, after proving the drawer really opens.

.DESCRIPTION
  Owner, 2026-12-11: the drawer opens by itself with every order paid in cash at the till (and with the Open-drawer button).
  The server queues the opening; the print agent of the printer the drawer is plugged into sends the pulse - but only
  when its settings say CashDrawerKickEnabled = true, which Setup never sets. This tool:

    1. finds that print agent's settings (C:\ProgramData\Falah\PrintAgent\<route>\appsettings.json, route Receipt by default),
    2. sends ONE test pulse with the common ESC/POS command and asks whether the drawer opened,
    3. if not, tries the other commands printers use (pin 5, DLE DC4, longer pulses), one at a time,
    4. saves the one that opened it, switches the drawer on and restarts that print agent.

  If none opens the drawer nothing is switched on and the settings are left as they were. Each pulse only opens the
  drawer; it moves no money and prints nothing. Run it on the PC the receipt printer and drawer are plugged into
  (the server PC at the restaurant): double-click Enable-CashDrawer.cmd. "Enable-CashDrawer.cmd off" switches it off.
#>
[CmdletBinding()]
param(
    [string] $Route = 'Receipt',
    [string] $ConfigRoot = (Join-Path $env:ProgramData 'Falah\PrintAgent'),
    [string] $InstallRoot = 'C:\Falah',
    [switch] $Off,
    [switch] $SkipServices,   # tests: no administrator rights asked, no service restarted
    [switch] $Elevated
)
$ErrorActionPreference = 'Stop'

# The pulses printers answer to, most common first (see AgentOptions.CashDrawerKickBytes).
# Restaurant, 2026-12-11: the XP-80C took the first three and the drawer stayed shut - so longer pulses, both pins, and
# the ASCII-'0' form some printers want are tried too.
$script:Pulses = @(
    @{ Bytes = '1B 70 00 19 FA'; Name = '1/8 ESC p, pin 2, short (most printers)' },
    @{ Bytes = '1B 70 01 19 FA'; Name = '2/8 ESC p, pin 5, short' },
    @{ Bytes = '10 14 01 00 05'; Name = '3/8 DLE DC4, pin 2 (real-time)' },
    @{ Bytes = '1B 70 00 64 FF'; Name = '4/8 ESC p, pin 2, long' },
    @{ Bytes = '1B 70 01 64 FF'; Name = '5/8 ESC p, pin 5, long' },
    @{ Bytes = '1B 70 30 37 79'; Name = '6/8 ESC p 0 (ASCII form)' },
    @{ Bytes = '1B 70 31 37 79'; Name = '7/8 ESC p 1 (ASCII form, pin 5)' },
    @{ Bytes = '10 14 01 01 05'; Name = '8/8 DLE DC4, pin 5 (real-time)' }
)

function Read-AgentConfig([string] $File) {
    $config = Get-Content -LiteralPath $File -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($p in @($config.PSObject.Properties | Where-Object Name -like '//*')) { $config.PSObject.Properties.Remove($p.Name) }
    return $config
}

function Save-AgentConfig($Config, [string] $File) {
    [IO.File]::WriteAllText($File, ($Config | ConvertTo-Json -Depth 20), (New-Object Text.UTF8Encoding($false)))
}

function Set-DrawerSettings($Config, [bool] $Enabled, [string] $Bytes) {
    $Config | Add-Member -NotePropertyName CashDrawerKickEnabled -NotePropertyValue $Enabled -Force
    $Config | Add-Member -NotePropertyName CashDrawerKickBytes -NotePropertyValue $Bytes -Force
    return $Config
}

function Invoke-Main {
    $isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $isAdmin -and -not $SkipServices) {
        Write-Host 'Asking for administrator rights...'
        $argsList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-Elevated', '-Route', $Route)
        if ($Off) { $argsList += '-Off' }
        Start-Process powershell.exe -Verb RunAs -ArgumentList $argsList
        return
    }

    $configFile = Join-Path $ConfigRoot "$Route\appsettings.json"
    if (-not (Test-Path -LiteralPath $configFile)) {
        $here = @(Get-ChildItem -LiteralPath $ConfigRoot -Directory -ErrorAction SilentlyContinue | ForEach-Object Name) -join ', '
        throw "No '$Route' print agent on this PC ($configFile not found). Print agents here: $(if ($here) { $here } else { 'none' }). Run this on the PC the receipt printer is plugged into."
    }
    $exe = Join-Path $InstallRoot "PrintAgent-$Route\Falah.PrintAgent.exe"
    if (-not (Test-Path -LiteralPath $exe)) { throw "The print agent program is missing ($exe). Re-run Setup on this PC." }
    $service = "FalahPrintAgent-$Route"

    $original = Get-Content -LiteralPath $configFile -Raw -Encoding UTF8
    $config = Read-AgentConfig $configFile
    Write-Host "Print agent: $Route  (printer: $($config.WindowsPrinterName))"

    if ($Off) {
        Save-AgentConfig (Set-DrawerSettings $config $false $(if ($config.CashDrawerKickBytes) { $config.CashDrawerKickBytes } else { $Pulses[0].Bytes })) $configFile
        if (-not $SkipServices) { Restart-Service -Name $service -ErrorAction SilentlyContinue }
        Write-Host "`nThe cash drawer is OFF for this printer. Run Enable-CashDrawer.cmd again to switch it on." -ForegroundColor Yellow
        return
    }

    Write-Host ''
    Write-Host 'Make sure the drawer is CLOSED and its cable is in the printer''s drawer port (RJ11/RJ12).'
    Read-Host 'Press Enter to send the first test pulse' | Out-Null

    foreach ($pulse in $Pulses) {
        # The test reads the same settings file the service does, so the bytes are tried exactly as they will be used.
        Save-AgentConfig (Set-DrawerSettings $config $false $pulse.Bytes) $configFile
        Write-Host "`nSending: $($pulse.Name)  [$($pulse.Bytes)]"
        & $exe $configFile --test-drawer
        if ($LASTEXITCODE -ne 0) {
            [IO.File]::WriteAllText($configFile, $original, (New-Object Text.UTF8Encoding($false)))
            throw "The printer did not take the pulse (exit $LASTEXITCODE). Check the printer is on and prints, then try again. Nothing was switched on."
        }
        $answer = (Read-Host 'Did the drawer open? (y = yes / n = no)').Trim().ToLowerInvariant()
        if ($answer -in @('y', 'yes')) {
            Save-AgentConfig (Set-DrawerSettings $config $true $pulse.Bytes) $configFile
            if (-not $SkipServices) { Restart-Service -Name $service }
            Write-Host "`nDONE. The cash drawer is ON with: $($pulse.Name)." -ForegroundColor Green
            Write-Host 'It opens by itself with every order paid in cash at the till, and with the Open-drawer button.'
            Write-Host 'Try it: make a small cash order at the till - the drawer should open within a few seconds.'
            return
        }
        Write-Host 'Trying the next command...'
    }

    [IO.File]::WriteAllText($configFile, $original, (New-Object Text.UTF8Encoding($false)))
    Write-Host "`nNone of the commands opened the drawer. Nothing was switched on; the settings are as they were." -ForegroundColor Yellow
    Write-Host 'Check: the drawer cable is in the PRINTER (not the PC), the drawer is not locked with its key, and the printer prints.'
}

if ($MyInvocation.InvocationName -ne '.') {
    try { Invoke-Main }
    catch { Write-Host "`nSTOPPED: $($_.Exception.Message)" -ForegroundColor Red }
    if ($Elevated) { Read-Host "`nPress Enter to close" | Out-Null }
}
