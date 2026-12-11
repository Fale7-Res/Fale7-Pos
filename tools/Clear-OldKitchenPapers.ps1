<#
.SYNOPSIS
  Removes the OLD kitchen papers (Charcoal / Grill) that were never printed, so a kitchen printer connected today
  prints only what is ordered from now on.

.DESCRIPTION
  Owner, 2026-12-09. No printer was set up for Charcoal or Grill since 2026-12-03, so every kitchen ticket stayed
  Pending (473 Charcoal and 2,687 Grill by 2026-12-07). The first printer connected would print all of them.

  What it removes: print jobs of the chosen routes that are Pending, were never attempted (AttemptCount = 0), are not
  claimed by an agent, are kitchen order tickets (not slips, not reprints) and were created more than
  -OlderThanMinutes ago. Nothing else is touched: no order, payment, stock or other print job. A job with no attempt
  has no attempt rows, so nothing else refers to it.

  Safety:
    * Without -Apply it only COUNTS (dry run).
    * With -Apply it refuses unless the database has a full backup finished in the last -MaxBackupAgeHours
      (SQL Server's own backup history - the Backup screen's backups count).
    * Before deleting it writes every removed job (id, order number, route, created time) to a CSV beside this
      script, then deletes exactly that set in ONE transaction, and rolls back if the count differs.
    * Never touches another database; -Database defaults to Falah, the restaurant's. Run it ON THE SERVER PC,
      BEFORE the kitchen printer is chosen in Setup.

.EXAMPLE
  .\Clear-OldKitchenPapers.ps1                 # count only
  .\Clear-OldKitchenPapers.ps1 -Apply          # remove
#>
[CmdletBinding()]
param(
    [string]   $Server = '.\SQLEXPRESS',
    [string]   $Database = 'Falah',
    [string[]] $Routes = @('Charcoal', 'Grill'),
    [int]      $OlderThanMinutes = 30,
    [int]      $MaxBackupAgeHours = 12,
    [string]   $OutputDirectory = '',
    [switch]   $Apply
)
$ErrorActionPreference = 'Stop'
if (-not $OutputDirectory) { $OutputDirectory = if ($PSScriptRoot) { $PSScriptRoot } else { (Get-Location).Path } }
if ($Routes | Where-Object { $_ -notin 'Charcoal', 'Grill' }) { throw "Only the kitchen routes Charcoal and Grill may be cleared." }
if ($OlderThanMinutes -lt 10) { throw "-OlderThanMinutes must be at least 10, so a ticket just ordered is never removed." }

$cs = "Server=$Server;Database=$Database;Integrated Security=True;TrustServerCertificate=True;Application Name=FalahClearKitchenPapers"
$cn = New-Object System.Data.SqlClient.SqlConnection($cs)
try { $cn.Open() } catch { throw "Cannot open database '$Database' on '$Server': $($_.Exception.Message)`nRun this on the server PC, as the Windows user that installed Falah." }

function Invoke-Rows([string] $sql, [System.Data.SqlClient.SqlTransaction] $tx = $null) {
    $cmd = $cn.CreateCommand(); $cmd.CommandText = $sql; $cmd.Transaction = $tx; $cmd.CommandTimeout = 120
    $t = New-Object System.Data.DataTable; $t.Load($cmd.ExecuteReader()); return , $t
}
function Invoke-Scalar([string] $sql, [System.Data.SqlClient.SqlTransaction] $tx = $null) {
    $cmd = $cn.CreateCommand(); $cmd.CommandText = $sql; $cmd.Transaction = $tx; $cmd.CommandTimeout = 120
    return $cmd.ExecuteScalar()
}

try {
    $routeList = ($Routes | ForEach-Object { "'$_'" }) -join ','
    # One definition of "an old kitchen paper nobody printed", used for the count, the export and the delete.
    $where = @"
Status = 'Pending' AND AttemptCount = 0
AND (ClaimedBy IS NULL OR ClaimedUntilUtc IS NULL OR ClaimedUntilUtc < SYSUTCDATETIME())
AND Route IN ($routeList)
AND (DocumentKind IS NULL OR DocumentKind = 'Order') AND IsReprint = 0
AND CreatedAtUtc < DATEADD(MINUTE, -$OlderThanMinutes, SYSUTCDATETIME())
AND NOT EXISTS (SELECT 1 FROM PrintJobAttempts a WHERE a.PrintJobId = PrintJobs.Id)
"@
    Write-Host ""
    Write-Host "Database : $Database on $Server"
    Write-Host "Routes   : $($Routes -join ', ')    older than $OlderThanMinutes minutes"
    $byDay = Invoke-Rows "SELECT Route, CONVERT(varchar(10), DATEADD(HOUR, 2, CreatedAtUtc), 120) AS Day, COUNT(*) AS Papers FROM PrintJobs WHERE $where GROUP BY Route, CONVERT(varchar(10), DATEADD(HOUR, 2, CreatedAtUtc), 120) ORDER BY Route, Day"
    $total = [int](Invoke-Scalar "SELECT COUNT(*) FROM PrintJobs WHERE $where")
    $others = [int](Invoke-Scalar "SELECT COUNT(*) FROM PrintJobs WHERE Status = 'Pending' AND NOT ($where)")
    if ($total -eq 0) { Write-Host "`nNothing to remove: no old unprinted kitchen papers."; return }
    Write-Host ""
    $byDay | Format-Table -AutoSize | Out-String | Write-Host
    Write-Host "Old kitchen papers that would be removed : $total"
    Write-Host "Other pending papers left untouched      : $others"

    if (-not $Apply) { Write-Host "`nDRY RUN - nothing was changed. Run again with -Apply to remove them."; return }

    # Backup guard: SQL Server's own history (a copy-only backup from the Backup screen counts).
    $last = Invoke-Scalar "SELECT MAX(backup_finish_date) FROM msdb.dbo.backupset WHERE database_name = N'$($Database.Replace("'", "''"))' AND type = 'D'"
    if ($last -is [DBNull] -or -not $last) { throw "No full backup of '$Database' is recorded. Make a backup from the Backup screen first." }
    $age = (Get-Date) - [datetime]$last
    if ($age.TotalHours -gt $MaxBackupAgeHours) {
        throw ("The newest backup of '$Database' finished {0:N1} hours ago ({1}). Make a new one from the Backup screen first (limit: $MaxBackupAgeHours hours)." -f $age.TotalHours, $last)
    }
    Write-Host ("Newest backup: {0} ({1:N1} hours ago) - OK" -f $last, $age.TotalHours)

    $tx = $cn.BeginTransaction()
    try {
        Invoke-Scalar "SELECT Id, OrderNumber, Route, CreatedAtUtc INTO #victims FROM PrintJobs WHERE $where; SELECT COUNT(*) FROM #victims" $tx | Out-Null
        $victims = Invoke-Rows "SELECT Id, OrderNumber, Route, CONVERT(varchar(19), CreatedAtUtc, 120) AS CreatedAtUtc FROM #victims ORDER BY Route, CreatedAtUtc" $tx
        $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
        $csv = Join-Path $OutputDirectory "Cleared-kitchen-papers-$stamp.csv"
        $victims | Export-Csv -Path $csv -NoTypeInformation -Encoding UTF8
        if ((Get-Item $csv).Length -eq 0 -or @(Import-Csv $csv).Count -ne $victims.Rows.Count) { throw "Could not write the record file $csv - nothing was deleted." }

        $cmd = $cn.CreateCommand(); $cmd.Transaction = $tx; $cmd.CommandTimeout = 300
        $cmd.CommandText = "DELETE j FROM PrintJobs j JOIN #victims v ON v.Id = j.Id WHERE j.Status = 'Pending' AND j.AttemptCount = 0 AND NOT EXISTS (SELECT 1 FROM PrintJobAttempts a WHERE a.PrintJobId = j.Id)"
        $deleted = $cmd.ExecuteNonQuery()
        if ($deleted -ne $victims.Rows.Count) { throw "Deleted $deleted but expected $($victims.Rows.Count) - rolled back, nothing changed." }
        $tx.Commit()
        Write-Host ""
        Write-Host "DONE. Removed $deleted old kitchen papers. Record of what was removed:"
        Write-Host "  $csv"
    }
    catch { try { $tx.Rollback() } catch { }; throw }
}
finally { $cn.Dispose() }
