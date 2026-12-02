namespace Falah.Infrastructure.Reports;

using Falah.Application.Reports;
using Falah.Domain.Common;
using Falah.Domain.Delivery;
using Falah.Domain.Employees;
using Falah.Domain.Financial;
using Falah.Domain.Inventory;
using Falah.Domain.Orders;
using Falah.Domain.Printing;
using Falah.Domain.Reports;
using Falah.Infrastructure.Employees;
using Falah.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Assembles the owner dashboard from the same rows every other screen reads.
///
/// It deliberately owns no financial rule of its own: sales come from ReportingQueryService, food
/// cost from the costing pipeline, supplier balances from the supplier ledger, and so on. If a
/// figure here ever disagreed with the screen it came from, that would be a defect, not a difference
/// of method - so nothing is recomputed a second way for convenience.
///
/// Treasury balances and outstanding obligations are deliberately NOT scoped to the reporting
/// period. What is in the drawer is what is in the drawer; asking "how much cash do I have" and
/// getting last Tuesday's answer would be worse than useless.
/// </summary>
public sealed class OwnerDashboardQueryService
{
    private readonly FalahDbContext _db;
    private readonly ReportingQueryService _reports;

    private readonly Microsoft.Extensions.Configuration.IConfiguration? _configuration;

    public OwnerDashboardQueryService(FalahDbContext db, ReportingQueryService reports,
        Microsoft.Extensions.Configuration.IConfiguration? configuration = null)
    {
        _db = db;
        _reports = reports;
        _configuration = configuration;
    }

    /// <summary>OPS-0006 (2026-11-22): the free space on the backup folder's disk, and whether it is low
    /// (under Backup:MinimumFreeMegabytes, default 5 GB, or three backups' worth). Null when unreadable.</summary>
    private (long? FreeBytes, bool Low) ReadBackupDisk(long? lastBackupBytes)
    {
        var directory = _configuration?["Backup:DefaultDirectory"];
        if (string.IsNullOrWhiteSpace(directory)) return (null, false);
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(directory));
            if (string.IsNullOrEmpty(root)) return (null, false);
            var drive = new DriveInfo(root);
            if (!drive.IsReady) return (null, false);
            var minimumMegabytes = long.TryParse(_configuration?["Backup:MinimumFreeMegabytes"], out var configured) && configured > 0 ? configured : 5120;
            var required = Math.Max(minimumMegabytes * 1024 * 1024, 3 * (lastBackupBytes ?? 0));
            return (drive.AvailableFreeSpace, drive.AvailableFreeSpace < required);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            return (null, false);
        }
    }

    public async Task<OwnerDashboardDto> GetAsync(BusinessDateRange range, CancellationToken ct = default)
    {
        var sales = await _reports.GetSalesReportAsync(range, null, ct);
        var tax = await _reports.GetTaxReportAsync(range, null, ct);
        var expenses = await _reports.GetExpenseReportAsync(range, null, ct);
        var refunds = await _reports.GetRefundActivityAsync(range, null, ct);
        var foodCost = await _reports.GetFoodCostReportAsync(range.From, range.To, ct);
        var significantActions = await _reports.GetSignificantActionsAsync(range.From, range.To, ct);

        var (start, end) = range.ToUtcRange();

        var cash = new CashPositionDto(
            sales.OrderCount, sales.GrossSalesPiastres, sales.NetSalesPiastres,
            sales.CollectedSalesPiastres, sales.PendingElectronicSalesPiastres, sales.CashWithDriversPiastres,
            sales.AverageOrderValuePiastres, sales.CashPiastres, sales.CardPiastres,
            sales.InstaPayPiastres, sales.WalletPiastres,
            sales.PickupPiastres, sales.TakeawayPiastres, sales.DeliveryPiastres,
            await CurrentTreasuryAsync(ct),
            await LoadSettledFromDriversAsync(start, end, ct),
            await LoadDriverFeesRetainedAsync(start, end, ct));

        var shortfall = await LoadCollectionShortfallAsync(range, ct);
        var leakage = await LoadLeakageAsync(range, sales, expenses.TotalPiastres, refunds.Count, start, end, shortfall, ct);
        var wages = await LoadWagesPostedAsync(range, ct);
        var driverPay = await LoadDriverCompensationAsync(range, ct);
        var profitability = BuildProfitability(sales, tax, foodCost, expenses.TotalPiastres, wages.Total, wages.Count, driverPay, shortfall);

        return new OwnerDashboardDto(
            range.From.ToString("yyyy-MM-dd"), range.To.ToString("yyyy-MM-dd"), range.DayCount,
            cash, leakage, profitability,
            await LoadAttentionAsync(range, ct),
            await LoadStockAsync(ct),
            await LoadObligationsAsync(start, end, ct),
            await LoadPeopleAsync(range, wages.Total, ct),
            await LoadHealthAsync(ct),
            significantActions.Count,
            await LoadTrendAsync(range, sales, expenses.TotalPiastres, ct));
    }

    /// <summary>The same figures for the comparable earlier period, plus the series a sparkline is
    /// drawn from. The comparable period comes from TrendRules, not from here: what counts as
    /// comparable is a rule about restaurants, not a detail of this query.</summary>
    private async Task<DashboardTrendDto> LoadTrendAsync(
        BusinessDateRange range, SalesReportDto sales, long expensesTotal, CancellationToken ct)
    {
        var previousRange = TrendRules.ComparablePeriod(range);

        // Reusing the same report methods keeps the comparison honest - the earlier figure is
        // computed exactly the way the current one was, including the cash-basis treatment of
        // money still sitting with a driver.
        var previousSales = await _reports.GetSalesReportAsync(previousRange, null, ct);
        var previousExpenses = await _reports.GetExpenseReportAsync(previousRange, null, ct);

        static ChangeDto Change(long current, long previous)
        {
            var c = TrendRules.Compare(current, previous);
            return new ChangeDto(c.CurrentPiastres, c.PreviousPiastres, c.DeltaPiastres, c.Percent);
        }

        var (granularity, series) = range.IsSingleDay
            ? ("hour", await LoadHourlySeriesAsync(range, ct))
            : ("day", await LoadDailySeriesAsync(range, ct));

        return new DashboardTrendDto(
            previousRange.From.ToString("yyyy-MM-dd"),
            previousRange.To.ToString("yyyy-MM-dd"),
            Change(sales.NetSalesPiastres, previousSales.NetSalesPiastres),
            Change(sales.CollectedSalesPiastres, previousSales.CollectedSalesPiastres),
            Change(sales.CashWithDriversPiastres, previousSales.CashWithDriversPiastres),
            Change(expensesTotal, previousExpenses.TotalPiastres),
            Change(sales.OrderCount, previousSales.OrderCount),
            granularity,
            series);
    }

    /// <summary>Each point is the sales made in it less the refunds made in it - the same basis
    /// SalesRules uses for the period total, so the points on the curve add up to the headline
    /// figure above it, and a refund shows on the day (or hour) it was paid, not the day of the sale.</summary>
    private async Task<List<TrendPointDto>> LoadDailySeriesAsync(BusinessDateRange range, CancellationToken ct)
    {
        var (start, end) = range.ToUtcRange();
        var rows = await LoadNetSalesEventsAsync(range, start, end, ct);

        var byDate = rows
            .GroupBy(r => BusinessClock.BusinessDate(r.AtUtc))
            .ToDictionary(g => g.Key, g => (Net: g.Sum(r => r.NetPiastres), Orders: g.Count(r => r.IsSale)));

        // Every day in the span gets a point, including the ones with no trade at all - a gap in a
        // curve reads as missing data, while a zero reads as a closed day, which is the truth.
        return range.Days()
            .Select(day =>
            {
                var found = byDate.TryGetValue(day, out var v) ? v : (Net: 0L, Orders: 0);
                return new TrendPointDto(day.ToString("MM-dd"), found.Net, found.Orders);
            })
            .ToList();
    }

    private async Task<List<TrendPointDto>> LoadHourlySeriesAsync(BusinessDateRange range, CancellationToken ct)
    {
        var (start, end) = range.ToUtcRange();
        var rows = await LoadNetSalesEventsAsync(range, start, end, ct);

        // Bucketed by the hour a Cairo clock on the wall would show, not by UTC.
        var byHour = rows
            .GroupBy(r => TimeZoneInfo.ConvertTime(r.AtUtc, BusinessClock.CairoTimeZone).Hour)
            .ToDictionary(g => g.Key, g => (Net: g.Sum(r => r.NetPiastres), Orders: g.Count(r => r.IsSale)));

        return Enumerable.Range(0, 24)
            .Select(hour =>
            {
                var found = byHour.TryGetValue(hour, out var v) ? v : (Net: 0L, Orders: 0);
                return new TrendPointDto($"{hour:00}", found.Net, found.Orders);
            })
            .ToList();
    }

    /// <summary>Every sale (at its full value) and every refund (negative) made in the span, each at
    /// the instant it happened. Cancelled orders are not sales, matching SalesRules' selection.
    ///
    /// Review 2026-12-02: a paid pickup edited upwards is its ORIGINAL sale at the instant it was made, plus the balance at the
    /// instant that was collected - the same two figures the sales report adds - not its edited total on the first date, and
    /// it is a sale from the moment it was paid even while its balance is still waiting.</summary>
    private async Task<List<(DateTimeOffset AtUtc, long NetPiastres, bool IsSale)>> LoadNetSalesEventsAsync(
        BusinessDateRange range, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        var sales = await _db.Orders.AsNoTracking()
            .Where(o => o.Status != Falah.Infrastructure.Orders.OrderEnumMapping.CancelledWire && o.CreatedAtUtc >= start && o.CreatedAtUtc < end)
            .Where(Falah.Infrastructure.Orders.PaidPickupAccounting.CountsAsSale)
            .Select(o => new { o.Id, o.CreatedAtUtc, o.TotalPiastres })
            .ToListAsync(ct);
        var baselines = await Falah.Infrastructure.Orders.PaidPickupAccounting.LoadBaselinesAsync(_db, sales.Select(o => o.Id).ToList(), ct);
        var balances = await Falah.Infrastructure.Orders.PaidPickupAccounting.LoadAdjustmentsAsync(_db, range, shiftId: null, ct);
        var refunds = await _db.OrderRefunds.AsNoTracking()
            .Where(r => r.CreatedAtUtc >= start && r.CreatedAtUtc < end)
            .Select(r => new { r.CreatedAtUtc, r.AmountPiastres })
            .ToListAsync(ct);

        return sales.Select(s => (s.CreatedAtUtc, baselines.TryGetValue(s.Id, out var baseline) ? baseline.TotalPiastres : s.TotalPiastres, true))
            .Concat(balances.Select(b => (b.TimestampUtc, b.Value.TotalPiastres, false)))
            .Concat(refunds.Select(r => (r.CreatedAtUtc, -r.AmountPiastres, false)))
            .ToList();
    }

    /// <summary>Current balances across every posted movement - not the period's, because the
    /// question this answers is "what do I hold right now".</summary>
    private async Task<TreasuryBalancesDto> CurrentTreasuryAsync(CancellationToken ct)
    {
        var movements = await _db.TreasuryMovements.AsNoTracking()
            .Where(m => m.Status == nameof(MovementStatus.Posted))
            .Select(m => new { m.SourceAccountId, m.DestinationAccountId, m.AmountPiastres })
            .ToListAsync(ct);
        long Balance(string account) => movements.Sum(m =>
            (m.DestinationAccountId == account ? m.AmountPiastres : 0) -
            (m.SourceAccountId == account ? m.AmountPiastres : 0));
        return new TreasuryBalancesDto(Balance(TreasuryAccounts.Main), Balance(TreasuryAccounts.Drawer),
            Balance(TreasuryAccounts.Bank), Balance(TreasuryAccounts.InstaPay), Balance(TreasuryAccounts.Wallet));
    }

    private async Task<LeakageDto> LoadLeakageAsync(
        BusinessDateRange range, SalesReportDto sales, long expensesTotal, int refundCount,
        DateTimeOffset start, DateTimeOffset end, CollectionShortfall shortfall, CancellationToken ct)
    {
        var lossTypes = new[] { nameof(StockMovementType.Waste), nameof(StockMovementType.Spoilage), nameof(StockMovementType.Breakage) };
        var losses = await _db.StockMovements.AsNoTracking()
            .Where(m => lossTypes.Contains(m.Type) && m.CreatedAtUtc >= start && m.CreatedAtUtc < end)
            .Select(m => m.LossValuePiastres).ToListAsync(ct);

        return new LeakageDto(
            sales.OffersValuePiastres, sales.CompsValuePiastres, sales.ManualDiscountsPiastres,
            sales.RefundsPiastres, refundCount,
            losses.Sum(v => v ?? 0), losses.Count, expensesTotal,
            shortfall.Piastres, shortfall.Count,
            losses.Count(v => v is null),
            shortfall.UnresolvedPiastres, shortfall.UnresolvedCount);
    }

    /// <summary>All of the period's shortfalls, and how much of them is unresolved, still owed, or given up.</summary>
    private readonly record struct CollectionShortfall(long Piastres, int Count, long UnresolvedPiastres, int UnresolvedCount, long ReceivablePiastres, long RealisedPiastres);

    /// <summary>
    /// AUD-03: what customers of the period's delivered orders paid below the amount due (approved at the delivery
    /// result). Same selection as the sales report - the period's non-cancelled orders by the instant they were sold -
    /// because the shortfall is a part of those sales that was never received.
    ///
    /// Classified by CollectionShortfallRules: only an approved discount or write-off is a realised reduction; a
    /// receivable is still owed; one nobody classified is unresolved. Neither of the last two is a loss.
    /// </summary>
    private async Task<CollectionShortfall> LoadCollectionShortfallAsync(BusinessDateRange range, CancellationToken ct)
    {
        var (start, end) = range.ToUtcRange();
        var cancelledWire = Falah.Infrastructure.Orders.OrderEnumMapping.ToWireString(OrderStatus.Cancelled);
        var gaps = await (from o in _db.Orders.AsNoTracking()
                          join d in _db.Deliveries.AsNoTracking() on o.Id equals d.OrderId
                          join c in _db.DriverCustodies.AsNoTracking() on d.Id equals c.DeliveryId
                          join r in _db.CollectionShortfallResolutions.AsNoTracking() on d.Id equals r.DeliveryId into rs
                          from r in rs.DefaultIfEmpty()
                          where o.Status != cancelledWire && o.CreatedAtUtc >= start && o.CreatedAtUtc < end
                              && d.DeliveredAtUtc != null && c.CollectedPiastres < c.ExpectedPiastres
                          select new { Gap = c.ExpectedPiastres - c.CollectedPiastres, Classification = r == null ? null : r.Classification })
            .ToListAsync(ct);
        var unresolved = gaps.Where(g => g.Classification is null).ToList();
        return new CollectionShortfall(gaps.Sum(g => g.Gap), gaps.Count, unresolved.Sum(g => g.Gap), unresolved.Count,
            gaps.Where(g => g.Classification is { } k && CollectionShortfallRules.IsReceivable(k)).Sum(g => g.Gap),
            gaps.Where(g => g.Classification is { } k && CollectionShortfallRules.IsRealisedReduction(k)).Sum(g => g.Gap));
    }

    /// <summary>Wages actually posted to employee ledgers in the period - daily wages, salaries,
    /// overtime and extra shifts. Advances and withdrawals are excluded: they move money the
    /// employee had already earned, so counting them as wage cost would double-count it.</summary>
    /// <summary>The total AND how many entries produced it. The count is what lets the wage ratio
    /// say "unknown" instead of "0%" for a period where nobody posted any labour at all.</summary>
    /// <summary>Salary accruals count on the day they were earned for (EmployeeLedgerPeriods), so a
    /// month of single days adds up to the month.</summary>
    private async Task<(long Total, int Count)> LoadWagesPostedAsync(BusinessDateRange range, CancellationToken ct)
    {
        // Deductions are part of the same cost: a late penalty or a docked day reduces what the
        // restaurant owes for that labour, exactly as PayrollRules nets them out of a payroll line.
        // Each entry contributes credit minus debit, so a deduction (a debit) lowers the total and an
        // earning reversed by a debit on its own type does too.
        var wageTypes = new[]
        {
            nameof(LedgerEntryType.DailyWage), nameof(LedgerEntryType.Salary),
            nameof(LedgerEntryType.Overtime), nameof(LedgerEntryType.ExtraShift),
            nameof(LedgerEntryType.Bonus), nameof(LedgerEntryType.OtherEarning),
            nameof(LedgerEntryType.Deduction),
            // PAYR-0021 (owner decision 2026-11-22): attendance-correction adjustments, as payroll counts them.
            nameof(LedgerEntryType.Adjustment),
        };
        var rows = await _db.EmployeeLedgerEntries.AsNoTracking()
            .ForDays(range.From, range.To)
            .Where(e => wageTypes.Contains(e.Type))
            .Select(e => e.CreditPiastres - e.DebitPiastres).ToListAsync(ct);
        return (rows.Sum(), rows.Count);
    }

    /// <summary>Profit is measured on what the restaurant keeps: net sales less the VAT collected on
    /// them (net of the VAT handed back with refunds), which is owed to the tax authority and was
    /// never the restaurant's revenue. With no tax rule enabled the two are the same figure.</summary>
    private static ProfitabilityDto BuildProfitability(
        SalesReportDto sales, TaxReportDto tax, FoodCostReportDto foodCost, long expenses, long wages, int wagePostingCount,
        DriverCompensation driverPay, CollectionShortfall shortfall)
    {
        var netSales = Money.FromPiastres(sales.NetSalesPiastres - tax.NetTaxPiastres);
        var knownFoodCost = Money.FromPiastres(foodCost.TotalFoodCostPiastres);

        var gross = ProfitabilityRules.ComputeGrossProfit(
            netSales, knownFoodCost, foodCost.SoldLineCount, foodCost.KnownLineCount);
        var operating = ProfitabilityRules.ComputeOperatingMargin(
            netSales, knownFoodCost, Money.FromPiastres(expenses), Money.FromPiastres(wages),
            foodCost.SoldLineCount, foodCost.KnownLineCount, wagePostingCount, Money.FromPiastres(driverPay.EarnedPiastres),
            Money.FromPiastres(shortfall.RealisedPiastres));

        return new ProfitabilityDto(
            gross.NetSales.Piastres, gross.KnownFoodCost?.Piastres, gross.GrossProfit?.Piastres,
            gross.FoodCostPercent, gross.GrossProfitPercent,
            wages, operating.WagePercent,
            operating.OperatingResult?.Piastres, operating.OperatingPercent,
            gross.SoldLineCount, gross.KnownLineCount, gross.IsComplete,
            foodCost.Missing,
            driverPay.EarnedPiastres, driverPay.PendingPiastres, driverPay.PendingCount, shortfall.RealisedPiastres,
            shortfall.UnresolvedPiastres, shortfall.ReceivablePiastres);
    }

    private readonly record struct DriverCompensation(long EarnedPiastres, long PendingPiastres, int PendingCount);

    /// <summary>
    /// AUD-02: the drivers' pay that the period's sales carry. Same selection as the sales report - the period's
    /// non-cancelled orders by the instant they were sold - so the cost sits in the same period as the fee revenue it
    /// offsets, however late the driver settles. A delivery earns its fee once its final outcome is Delivered (a
    /// return after delivery earns nothing), exactly DriverSettlementRules.FeeEntitlement. One not resolved yet is
    /// reported as pending: it is owed only if it is delivered.
    /// </summary>
    private async Task<DriverCompensation> LoadDriverCompensationAsync(BusinessDateRange range, CancellationToken ct)
    {
        var (start, end) = range.ToUtcRange();
        var cancelledWire = Falah.Infrastructure.Orders.OrderEnumMapping.ToWireString(OrderStatus.Cancelled);
        var cancelledDelivery = nameof(DeliveryStatus.Cancelled);
        var rows = await (from o in _db.Orders.AsNoTracking()
                          join d in _db.Deliveries.AsNoTracking() on o.Id equals d.OrderId
                          where o.Status != cancelledWire && o.CreatedAtUtc >= start && o.CreatedAtUtc < end
                              && o.DeliveryFeePiastres > 0 && d.Status != cancelledDelivery
                          select new { o.DeliveryFeePiastres, d.DeliveredAtUtc, d.FailedAtUtc, d.ReturnedAtUtc })
            .ToListAsync(ct);

        var earned = rows.Where(r => r.ReturnedAtUtc == null && r.DeliveredAtUtc != null).ToList();
        var pending = rows.Where(r => r.ReturnedAtUtc == null && r.DeliveredAtUtc == null && r.FailedAtUtc == null).ToList();
        return new DriverCompensation(earned.Sum(r => r.DeliveryFeePiastres), pending.Sum(r => r.DeliveryFeePiastres), pending.Count);
    }

    /// <summary>Driver custody that reached the restaurant's own treasury during the period. It is
    /// the reconciling line between "collected" and the four payment-channel figures: a settled COD
    /// order counts as collected, but its money arrived through a settlement movement rather than
    /// through any sale's payment leg, so it appears in neither cash nor card nor instapay.</summary>
    private async Task<long> LoadSettledFromDriversAsync(DateTimeOffset start, DateTimeOffset end, CancellationToken ct) =>
        await _db.TreasuryMovements.AsNoTracking()
            .Where(m => m.Type == "driver_settlement" && m.Status == nameof(MovementStatus.Posted)
                && m.CreatedAtUtc >= start && m.CreatedAtUtc < end)
            .SumAsync(m => (long?)m.AmountPiastres, ct) ?? 0;

    /// <summary>Delivery fees the drivers kept out of collected cash in the period, less fees the drawer paid out to
    /// them (DriverSettlementRules): with LoadSettledFromDriversAsync, what the settled delivery orders brought in.</summary>
    private async Task<long> LoadDriverFeesRetainedAsync(DateTimeOffset start, DateTimeOffset end, CancellationToken ct) =>
        await _db.DriverSettlements.AsNoTracking()
            .Where(s => s.CreatedAtUtc >= start && s.CreatedAtUtc < end)
            .SumAsync(s => (long?)(s.FeeEntitlementPiastres - s.PaidToDriverPiastres), ct) ?? 0;

    private async Task<AttentionDto> LoadAttentionAsync(BusinessDateRange range, CancellationToken ct)
    {
        var openDay = await _db.BusinessDays.AsNoTracking()
            .FirstOrDefaultAsync(d => d.Status == nameof(Falah.Domain.BusinessDay.BusinessDayStatus.Open), ct);
        // Measured against the real business date now, not against the reporting range - a day left
        // open is stale relative to today no matter which period the owner happens to be reading.
        int? openDayAge = openDay is null ? null
            : Math.Max(0, BusinessClock.Today().DayNumber - openDay.BusinessDate.DayNumber);

        var (costStart, costEnd) = range.ToUtcRange();
        var unusualCostChanges = await _db.AuditEvents.AsNoTracking()
            .CountAsync(e => e.Category == "inventory_cost" && e.Severity == "warning"
                && e.TimestampUtc >= costStart && e.TimestampUtc < costEnd, ct);

        var threshold = await Falah.Infrastructure.Shifts.PrepareShiftCloseHandler.ReadDiscrepancyThresholdAsync(_db, ct);

        var shifts = await _db.Shifts.AsNoTracking()
            .Where(s => s.BusinessDate >= range.From && s.BusinessDate <= range.To)
            .Select(s => new { s.Status, s.CashDifferencePiastres, s.DifferenceAuthorizedBy })
            .ToListAsync(ct);

        var withDifference = shifts.Where(s => s.CashDifferencePiastres != null && s.CashDifferencePiastres != 0).ToList();

        var custodies = await _db.DriverCustodies.AsNoTracking()
            .Where(c => c.Status != nameof(CustodyStatus.Settled))
            .Select(c => c.ExpectedPiastres).ToListAsync(ct);

        // The same list the pending-electronic report shows, so the count, the amount and the age
        // here are the figures behind it (and the status is compared in its stored lower-case form,
        // not left to the database collation's case-insensitivity).
        var pendingElectronic = await _reports.GetPendingElectronicAsync(ct);

        // FIN-0042: paid delivery orders that never reached the customer and are not fully refunded.
        // A cash-on-delivery order is voided by its failed result and never counts (it is not IsPaid).
        var cancelledWire = Falah.Infrastructure.Orders.OrderEnumMapping.ToWireString(OrderStatus.Cancelled);
        var failedStatuses = new[] { nameof(DeliveryStatus.Failed), nameof(DeliveryStatus.Returned) };
        var paidUndelivered = await (from d in _db.Deliveries.AsNoTracking()
                                     join o in _db.Orders.AsNoTracking() on d.OrderId equals o.Id
                                     where failedStatuses.Contains(d.Status) && o.IsPaid && o.Status != cancelledWire
                                         && o.RefundAmountPiastres < o.TotalPiastres
                                     select o.TotalPiastres - o.RefundAmountPiastres).ToListAsync(ct);

        var openExceptions = await _db.ControlExceptionStates.AsNoTracking()
            .CountAsync(e => e.Status == "Open", ct);

        var day = await _db.BusinessDays.AsNoTracking()
            .FirstOrDefaultAsync(d => d.Status == nameof(Falah.Domain.BusinessDay.BusinessDayStatus.Open), ct);

        var blockerCount = 0;
        if (day is not null)
        {
            var blockers = await Falah.Infrastructure.ControlCenter.BusinessDayCloseEvaluator.EvaluateAsync(_db, day, ct);
            blockerCount = blockers.Count;
        }

        return new AttentionDto(
            OpenShiftCount: shifts.Count(s => s.Status != "Closed"),
            ShiftsWithDiscrepancyCount: withDifference.Count,
            ShiftShortagePiastres: withDifference.Where(s => s.CashDifferencePiastres < 0).Sum(s => -s.CashDifferencePiastres!.Value),
            ShiftOveragePiastres: withDifference.Where(s => s.CashDifferencePiastres > 0).Sum(s => s.CashDifferencePiastres!.Value),
            // A difference beyond the configured threshold that nobody authorised is the one a
            // manager has to answer for - it is also what blocks the business day from closing.
            UnauthorizedShiftDiscrepancyCount: withDifference.Count(s => s.DifferenceAuthorizedBy == null
                && (s.CashDifferencePiastres > threshold || s.CashDifferencePiastres < -threshold)),
            UnsettledCustodyCount: custodies.Count,
            UnsettledCustodyPiastres: custodies.Sum(),
            PendingElectronicOrderCount: pendingElectronic.Count,
            OpenExceptionCount: openExceptions,
            CloseBlockerCount: blockerCount,
            HasOpenBusinessDay: day is not null,
            OpenBusinessDayAgeDays: openDayAge,
            UnusualCostChangeCount: unusualCostChanges,
            PendingElectronicPiastres: pendingElectronic.TotalPiastres,
            OldestPendingElectronicMinutes: pendingElectronic.OldestAgeMinutes,
            PaidUndeliveredOrderCount: paidUndelivered.Count,
            PaidUndeliveredOwedPiastres: paidUndelivered.Sum());
    }

    private async Task<StockPositionDto> LoadStockAsync(CancellationToken ct)
    {
        var items = await _db.InventoryItems.AsNoTracking().Where(i => i.Active)
            .Select(i => new { i.Id, i.Name, i.Unit, i.MinimumMilliUnits }).ToListAsync(ct);
        var balances = await _db.StockMovements.AsNoTracking()
            .GroupBy(m => m.InventoryItemId)
            // Quantities are stored unsigned; the direction says which way they moved. Summing them
            // bare made every usage and every waste RAISE the balance tested against the minimum.
            .Select(g => new { InventoryItemId = g.Key, Balance = g.Sum(m => m.Direction == nameof(StockDirection.In) ? m.QuantityMilliUnits : -m.QuantityMilliUnits) })
            .ToDictionaryAsync(x => x.InventoryItemId, x => x.Balance, ct);

        var low = items
            .Select(i => new { i.Id, i.Name, i.Unit, i.MinimumMilliUnits, Balance = balances.GetValueOrDefault(i.Id) })
            // Same test the inventory screen uses, so the count here and the list there agree.
            .Where(i => i.Balance <= i.MinimumMilliUnits && i.MinimumMilliUnits > 0)
            .OrderBy(i => i.Balance - i.MinimumMilliUnits)
            .Select(i => new LowStockItemDto(i.Id, i.Name, i.Unit, i.Balance, i.MinimumMilliUnits))
            .ToList();

        return new StockPositionDto(items.Count, low.Count, low);
    }

    private async Task<ObligationsDto> LoadObligationsAsync(DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        // The supplier ledger is the source of truth for what is owed - the same one the per-supplier
        // screen reads - so this total can never drift from the detail behind it.
        var supplierRows = await _db.SupplierLedgerEntries.AsNoTracking()
            .GroupBy(e => e.SupplierId)
            .Select(g => new { SupplierId = g.Key, Outstanding = g.Sum(e => e.DebitPiastres - e.CreditPiastres) })
            .ToListAsync(ct);
        var owing = supplierRows.Where(r => r.Outstanding > 0).ToList();

        var purchases = await _db.Purchases.AsNoTracking()
            .Where(p => p.CreatedAtUtc >= start && p.CreatedAtUtc < end)
            .Select(p => new { p.TotalPiastres, p.PaidPiastres }).ToListAsync(ct);

        var employeeRows = await _db.EmployeeLedgerEntries.AsNoTracking()
            .GroupBy(e => e.EmployeeId)
            .Select(g => new { EmployeeId = g.Key, Balance = g.Sum(e => e.CreditPiastres - e.DebitPiastres) })
            .ToListAsync(ct);
        var owedEmployees = employeeRows.Where(r => r.Balance > 0).ToList();

        // Aging is deliberately NOT period-scoped: an invoice that fell overdue last month is still
        // overdue while the owner looks at this week.
        var asOf = BusinessClock.Today();
        var openInvoices = await _db.Purchases.AsNoTracking()
            .Where(p => p.RemainingAmountPiastres > 0 && p.Status != "cancelled")
            .Select(p => new { p.RemainingAmountPiastres, p.DueDate }).ToListAsync(ct);

        var overdueInvoices = openInvoices
            .Select(p => new { p.RemainingAmountPiastres, Days = Falah.Domain.Purchasing.PayablesAging.DaysOverdue(p.DueDate, asOf) })
            .Where(p => p.Days is > 0).ToList();
        var unscheduledInvoices = openInvoices.Where(p => p.DueDate is null).ToList();

        return new ObligationsDto(
            owing.Sum(r => r.Outstanding), owing.Count,
            purchases.Sum(p => p.TotalPiastres), purchases.Sum(p => p.PaidPiastres),
            owedEmployees.Sum(r => r.Balance), owedEmployees.Count,
            overdueInvoices.Sum(p => p.RemainingAmountPiastres), overdueInvoices.Count,
            unscheduledInvoices.Sum(p => p.RemainingAmountPiastres), unscheduledInvoices.Count,
            overdueInvoices.Count == 0 ? 0 : overdueInvoices.Max(p => p.Days!.Value));
    }

    private async Task<PeopleDto> LoadPeopleAsync(BusinessDateRange range, long wages, CancellationToken ct)
    {
        var records = await _db.AttendanceRecords.AsNoTracking()
            .Where(a => a.Date >= range.From && a.Date <= range.To)
            .Select(a => new { a.Status, a.LateMinutes }).ToListAsync(ct);

        return new PeopleDto(
            records.Count,
            records.Count(a => a.Status == nameof(AttendanceStatus.Present)),
            records.Count(a => a.Status == nameof(AttendanceStatus.Late)),
            records.Count(a => a.Status == nameof(AttendanceStatus.Absent)),
            records.Count(a => a.Status == nameof(AttendanceStatus.MissingFingerprint)),
            records.Sum(a => a.LateMinutes),
            wages);
    }

    private async Task<SystemHealthDto> LoadHealthAsync(CancellationToken ct)
    {
        var backups = await _db.BackupRecords.AsNoTracking()
            .Where(b => b.Kind == nameof(Persistence.Entities.BackupRecordKind.Backup))
            .Select(b => new { b.Status, b.CompletedAtUtc, b.VerificationStatus, b.FileSizeBytes })
            .ToListAsync(ct);

        var lastCompleted = backups
            .Where(b => b.Status == nameof(Persistence.Entities.BackupRecordStatus.Succeeded) && b.CompletedAtUtc != null)
            .OrderByDescending(b => b.CompletedAtUtc)
            .FirstOrDefault();

        // Audit 2026-11-18: this loaded every print job and every attempt ever made, per route, on each
        // dashboard load - about a thousand jobs a day, so it slowed down for as long as the restaurant
        // ran. The same figures are now aggregated by the database and only the answers come back.
        var routes = new List<PrintRouteHealthDto>();
        var now = DateTimeOffset.UtcNow;
        const string pendingStatus = nameof(PrintJobStatus.Pending);
        const string failedStatus = nameof(PrintJobStatus.Failed);
        var jobCounts = await _db.PrintJobs.AsNoTracking()
            .Where(j => j.Status == pendingStatus || j.Status == failedStatus)
            .GroupBy(j => new { j.Route, j.Status })
            .Select(g => new { g.Key.Route, g.Key.Status, Count = g.Count(), Oldest = g.Min(j => j.CreatedAtUtc) })
            .ToListAsync(ct);
        var lastAttempts = await (
                from a in _db.PrintJobAttempts.AsNoTracking()
                join j in _db.PrintJobs.AsNoTracking() on a.PrintJobId equals j.Id
                group a by new { j.Route, a.Succeeded } into g
                select new { g.Key.Route, g.Key.Succeeded, Last = g.Max(x => x.AttemptedAtUtc) })
            .ToListAsync(ct);

        // The delivery order paper is retired (owner, 2026-12-02): its route is not a printer to watch any more.
        foreach (var route in Enum.GetNames<PrintRoute>().Where(r => r != nameof(PrintRoute.DeliveryOrder)))
        {
            var pending = jobCounts.FirstOrDefault(c => c.Route == route && c.Status == pendingStatus);
            var failedCount = jobCounts.FirstOrDefault(c => c.Route == route && c.Status == failedStatus)?.Count ?? 0;
            var lastSuccessAt = lastAttempts.FirstOrDefault(a => a.Route == route && a.Succeeded)?.Last;
            var lastFailureAt = lastAttempts.FirstOrDefault(a => a.Route == route && !a.Succeeded)?.Last;
            string? lastError = null;
            if (lastFailureAt is { } failedAt)
            {
                lastError = await (
                        from a in _db.PrintJobAttempts.AsNoTracking()
                        join j in _db.PrintJobs.AsNoTracking() on a.PrintJobId equals j.Id
                        where j.Route == route && !a.Succeeded && a.AttemptedAtUtc == failedAt
                        select a.Error)
                    .FirstOrDefaultAsync(ct);
            }

            routes.Add(new PrintRouteHealthDto(
                route,
                pending?.Count ?? 0,
                pending is { Count: > 0 } ? Math.Round((now - pending.Oldest).TotalMinutes, 1) : null,
                lastSuccessAt,
                lastFailureAt,
                lastError,
                failedCount));
        }

        var (diskFree, diskLow) = ReadBackupDisk(lastCompleted?.FileSizeBytes);
        return new SystemHealthDto(
            lastCompleted?.CompletedAtUtc,
            lastCompleted?.CompletedAtUtc is { } at ? Math.Round((now - at).TotalHours, 1) : null,
            lastCompleted?.VerificationStatus,
            backups.Count(b => b.Status == nameof(Persistence.Entities.BackupRecordStatus.Failed)),
            routes,
            diskFree,
            diskLow);
    }
}
