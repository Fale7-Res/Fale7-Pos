<#
.SYNOPSIS
  Raises the server's "too many wrong PINs" limits so far that a PC is practically never stopped (owner's decision).

.DESCRIPTION
  Owner, 2026-12-10. Print agents holding an old PIN stopped the cashier PC and the call-center PC for 14-22 hours, twice
  in two days. The owner asked for the stop to stop happening to him, even at the price of the protection.

  What it does (run it ON THE SERVER PC; it asks for administrator rights):
    - writes five Security__Login__* values into the FalahServer service environment (the same place Setup keeps the
      server's settings; Install-Server.ps1 now writes the same values, so a later Setup keeps them),
    - restarts the FalahServer service (about 30 seconds without a server; do it between orders). The wrong-PIN counts
      are read back from the audit trail at start-up, so every machine counted today is free the moment it is up.

  What stays: the server still allows ten login requests a minute per machine (RateLimit:Login), so a person guessing at
  a keyboard is still slowed to a crawl. What goes: the stop after five wrong PINs, and the server-wide stop.

  Undo with -Undo (back to 5 wrong PINs per 15 minutes per machine).
#>
[CmdletBinding()]
param(
    [switch] $Undo,
    [string] $ServiceName = 'FalahServer',
    [switch] $NoRestart,
    [switch] $Elevated
)
$ErrorActionPreference = 'Stop'

# Wide, not infinite: nothing a stale print agent or a clumsy cashier can reach in a day.
$Relaxed = [ordered]@{
    'Security__Login__PerSourceFailures'      = '1000'
    'Security__Login__PerSourceDailyFailures' = '5000'
    'Security__Login__GlobalFailures'         = '5000'
    'Security__Login__GlobalDailyFailures'    = '20000'
    'Security__Login__MaxConcurrentVerifications' = '4'
}

# The service environment is a list of NAME=value lines; replace or drop only ours, keep every other line as it is.
function Merge-Environment([string[]] $Lines, [System.Collections.IDictionary] $Ours, [switch] $Remove) {
    $keep = @($Lines | Where-Object {
        $line = $_
        $line -and -not (@($Ours.Keys) | Where-Object { $line.StartsWith("$_=", [StringComparison]::OrdinalIgnoreCase) })
    })
    if ($Remove) { return $keep }
    return @($keep + @($Ours.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" }))
}

function Invoke-Main {
    $isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $isAdmin) {
        Write-Host 'Asking for administrator rights...'
        $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-Elevated')
        if ($Undo) { $argList += '-Undo' }
        Start-Process powershell.exe -Verb RunAs -ArgumentList $argList
        return
    }
    $key = "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName"
    if (-not (Test-Path $key)) { throw "There is no service named $ServiceName on this PC. Run this on the SERVER PC." }
    $current = @((Get-ItemProperty -Path $key -Name Environment -ErrorAction SilentlyContinue).Environment)
    $updated = Merge-Environment $current $Relaxed -Remove:$Undo
    Set-ItemProperty -Path $key -Name Environment -Type MultiString -Value $updated
    if ($Undo) { Write-Host 'Limits are back to the defaults (5 wrong PINs per 15 minutes per machine).' }
    else { Write-Host 'Limits raised: 1000 wrong PINs per 15 minutes per machine, 5000 a day; 5000 / 20000 for the whole server.' }

    if ($NoRestart) { Write-Host 'Not restarted (-NoRestart). The new limits apply after the service restarts.'; return }
    Write-Host 'Restarting the server service (about 30 seconds)...'
    Restart-Service -Name $ServiceName -Force
    (Get-Service $ServiceName).WaitForStatus('Running', '00:01:00')
    Write-Host 'Server is running. Every machine is free to log in now.'
}

if ($MyInvocation.InvocationName -ne '.') {
    try { Invoke-Main }
    catch { Write-Host "`nSTOPPED: $($_.Exception.Message)" -ForegroundColor Red }
    if ($Elevated) { Read-Host "`nPress Enter to close" | Out-Null }
}
