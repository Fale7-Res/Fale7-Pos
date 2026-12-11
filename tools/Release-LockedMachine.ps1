<#
.SYNOPSIS
  Lets a machine that the server stopped (too many wrong PINs, "try again after N hours") log in again.

.DESCRIPTION
  Owner, 2026-12-09. The call-center PC was stopped for 14 hours: its print agents kept sending an old PIN, and every
  wrong PIN counts against the whole machine, so the call-center program could not log in either. The server already
  has the way out (a user administrator may release a machine; it is recorded in the audit trail as
  "login_source_cleared"), but no screen offers it. This does exactly that, with the owner's own PIN:

    1. asks for the owner PIN (typed hidden; never shown, saved or written anywhere),
    2. lists the machines the server is counting, and for how long each one is stopped,
    3. releases the ones you choose.

  Fix the cause FIRST, or the machine is stopped again in minutes: the print agents on that machine must hold the
  PIN of their print user (Setup -> printers page), or be stopped (services.msc -> FalahPrintAgent-*).
  Run it ON THE SERVER PC (or any PC that can reach the server). Type your PIN at most twice: a wrong PIN here
  counts against this PC too.
#>
[CmdletBinding()]
param([string] $ServerUrl = '')
$ErrorActionPreference = 'Stop'
if (-not $ServerUrl) {
    $ServerUrl = [Environment]::GetEnvironmentVariable('FALAH_SERVER_URL', 'Machine')
    if (-not $ServerUrl) { $ServerUrl = [Environment]::GetEnvironmentVariable('FALAH_SERVER_URL', 'User') }
    if (-not $ServerUrl) { $ServerUrl = 'https://localhost:5443' }
}
$ServerUrl = $ServerUrl.TrimEnd('/')
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

function Read-ServerError($err) {
    try { $r = $err.Exception.Response; if ($r) { $sr = New-Object IO.StreamReader($r.GetResponseStream()); return $sr.ReadToEnd() } } catch { }
    return $err.Exception.Message
}

Write-Host ""
Write-Host "Server: $ServerUrl"
$secure = Read-Host 'Owner PIN (typing is hidden)' -AsSecureString
$ptr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
try { $plain = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr) } finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr) }
if ([string]::IsNullOrWhiteSpace($plain)) { throw "No PIN typed." }

try {
    $login = Invoke-RestMethod -Method Post -Uri "$ServerUrl/api/auth/login-by-pin" -ContentType 'application/json' -Body (@{ pin = $plain } | ConvertTo-Json) -TimeoutSec 30
}
catch { throw ("Login refused: " + (Read-ServerError $_)) }
finally { $plain = $null }

$headers = @{ Authorization = "Bearer $($login.token)" }
Write-Host "Logged in as: $($login.name)"
try {
    # Windows PowerShell 5.1 hands a JSON array back as ONE object; piping it unrolls it into the machines.
    $raw = Invoke-RestMethod -Method Get -Uri "$ServerUrl/api/security/login-sources" -Headers $headers -TimeoutSec 30
    $sources = @($raw | ForEach-Object { $_ })
    $stopped = @($sources | Where-Object { $_.refusedForSeconds -gt 0 })
    if ($sources.Count -eq 0) { Write-Host "`nThe server is not counting any wrong PIN. No machine is stopped."; return }

    Write-Host "`nMachines the server is counting:`n"
    $i = 0
    $rows = foreach ($s in $sources) {
        $i++
        $h = [math]::Floor($s.refusedForSeconds / 3600); $m = [math]::Ceiling(($s.refusedForSeconds % 3600) / 60)
        [pscustomobject]@{ No = $i; Machine = $s.source; WrongToday = $s.wrongPinsToday; Stopped = $(if ($s.refusedForSeconds -gt 0) { "yes - another ${h}h ${m}m" } else { 'no' }); LastWrong = $s.lastWrongPinUtc }
    }
    $rows | Format-Table -AutoSize | Out-String | Write-Host
    $answer = Read-Host "Type the No of the machine to release, or ALL for every stopped machine, or press Enter to do nothing"
    $chosen = @()
    if ($answer -eq 'ALL') { $chosen = $stopped }
    elseif ($answer -match '^\d+$' -and [int]$answer -ge 1 -and [int]$answer -le $sources.Count) { $chosen = @($sources[[int]$answer - 1]) }
    if ($chosen.Count -eq 0) { Write-Host "Nothing released."; return }
    foreach ($c in $chosen) {
        Invoke-RestMethod -Method Post -Uri "$ServerUrl/api/security/login-sources/clear" -Headers $headers -ContentType 'application/json' -Body (@{ source = $c.source } | ConvertTo-Json) -TimeoutSec 30 | Out-Null
        Write-Host "Released: $($c.source)"
    }
    Write-Host "`nDone. The machine can log in again now. (Recorded in the audit trail.)"
}
catch { throw ("Failed: " + (Read-ServerError $_)) }
finally {
    try { Invoke-RestMethod -Method Post -Uri "$ServerUrl/api/auth/logout" -Headers $headers -TimeoutSec 15 | Out-Null } catch { }
}
