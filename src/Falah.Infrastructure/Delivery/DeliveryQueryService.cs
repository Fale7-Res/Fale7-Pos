namespace Falah.Infrastructure.Delivery;

using Falah.Application.Delivery;
using Falah.Domain.Common;
using Falah.Domain.Delivery;
using Falah.Infrastructure.Orders;
using Falah.Infrastructure.Persistence;
using Falah.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

public sealed class DeliveryQueryService
{
    private readonly FalahDbContext _db;
    public DeliveryQueryService(FalahDbContext db) => _db = db;

    public Task<List<DriverDto>> ListActiveDriversAsync(CancellationToken ct = default) =>
        ListDriversAsync(_db.Drivers.AsNoTracking().Where(d => d.Active), ct);

    /// <summary>Management view, including deactivated drivers - distinct from the dispatch-facing
    /// ListActiveDriversAsync above, same active-vs-all split this codebase already uses for
    /// Categories/Products.</summary>
    public Task<List<DriverDto>> ListAllDriversAsync(CancellationToken ct = default) =>
        ListDriversAsync(_db.Drivers.AsNoTracking(), ct);

    /// <summary>Each driver with what is still open on his name, whether or not any money is: a driver holding only failed
    /// orders owes nothing and still holds the business day open until he is settled (restaurant, 2026-12-04).</summary>
    private async Task<List<DriverDto>> ListDriversAsync(IQueryable<DriverEntity> query, CancellationToken ct)
    {
        var drivers = await query.ToListAsync(ct);
        var unsettled = await _db.Deliveries.AsNoTracking()
            .Where(d => d.DriverId != null && d.Status != nameof(DeliveryStatus.Settled) && d.Status != nameof(DeliveryStatus.Cancelled))
            .GroupBy(d => new { d.DriverId, d.Status })
            .Select(g => new { g.Key.DriverId, g.Key.Status, Count = g.Count() })
            .ToListAsync(ct);
        var balances = (await DriverBalances.OpenAsync(_db, ct)).ToDictionary(b => b.DriverId, b => b.CarriedPiastres);
        return drivers.Select(d =>
        {
            var mine = unsettled.Where(u => u.DriverId == d.Id).ToList();
            var stillOut = mine.Where(u => u.Status is nameof(DeliveryStatus.Assigned) or nameof(DeliveryStatus.HandedToDriver)
                or nameof(DeliveryStatus.OutForDelivery)).Sum(u => u.Count);
            return new DriverDto(d.Id, d.Name, d.Active, d.Phone, mine.Sum(u => u.Count), stillOut, balances.GetValueOrDefault(d.Id));
        }).ToList();
    }

    public Task<List<DeliveryServiceDto>> ListActiveDeliveryServicesAsync(CancellationToken ct = default) =>
        _db.DeliveryServices.AsNoTracking().Where(s => s.Active)
            .Select(s => new DeliveryServiceDto(s.Id, s.Name, s.FeePiastres, s.Active, s.CreatedBy, s.CreatedAtUtc)).ToListAsync(ct);

    public Task<List<DeliveryServiceDto>> ListAllDeliveryServicesAsync(CancellationToken ct = default) =>
        _db.DeliveryServices.AsNoTracking()
            .Select(s => new DeliveryServiceDto(s.Id, s.Name, s.FeePiastres, s.Active, s.CreatedBy, s.CreatedAtUtc)).ToListAsync(ct);

    public Task<List<DeliveryDto>> ListReadyForDispatchAsync(CancellationToken ct = default) =>
        ListByStatusAsync(nameof(DeliveryStatus.Ready), ct);

    /// <summary>Every delivery still in play, whatever its stage - the read a dispatch board needs.
    /// ListReadyForDispatchAsync alone cannot drive that screen: a delivery is created as `New` at
    /// checkout and only becomes `Ready` when someone marks it so, which nobody could do while the
    /// only list available excluded `New` entirely. Terminal states (Delivered/Failed/Returned/
    /// Settled/Cancelled) are excluded - they belong to reporting and settlement, not to the live
    /// board. Read-only: composes exactly the same DeliveryDto the sibling queries already return,
    /// adds no new business rule and writes nothing.</summary>
    public Task<List<DeliveryDto>> ListDispatchBoardAsync(CancellationToken ct = default) =>
        QueryToDtos(_db.Deliveries.AsNoTracking().Where(d =>
            d.Status == nameof(DeliveryStatus.New) ||
            d.Status == nameof(DeliveryStatus.Preparing) ||
            d.Status == nameof(DeliveryStatus.Ready) ||
            d.Status == nameof(DeliveryStatus.Assigned) ||
            d.Status == nameof(DeliveryStatus.HandedToDriver) ||
            d.Status == nameof(DeliveryStatus.OutForDelivery)), ct);

    public Task<List<DeliveryDto>> ListActiveForDriverAsync(string driverId, CancellationToken ct = default) =>
        QueryToDtos(_db.Deliveries.AsNoTracking().Where(d => d.DriverId == driverId
            && (d.Status == nameof(DeliveryStatus.Assigned) || d.Status == nameof(DeliveryStatus.HandedToDriver) || d.Status == nameof(DeliveryStatus.OutForDelivery))), ct);

    private Task<List<DeliveryDto>> ListByStatusAsync(string status, CancellationToken ct) =>
        QueryToDtos(_db.Deliveries.AsNoTracking().Where(d => d.Status == status), ct);

    private async Task<List<DeliveryDto>> QueryToDtos(IQueryable<Persistence.Entities.DeliveryEntity> query, CancellationToken ct)
    {
        var deliveries = await query.OrderBy(d => d.CreatedAtUtc).ToListAsync(ct);
        var orderIds = deliveries.Select(d => d.OrderId).ToList();
        var orders = (await _db.Orders.AsNoTracking().Where(o => orderIds.Contains(o.Id)).ToListAsync(ct)).ToDictionary(o => o.Id);
        var driverIds = deliveries.Where(d => d.DriverId is not null).Select(d => d.DriverId!).Distinct().ToList();
        var drivers = (await _db.Drivers.AsNoTracking().Where(d => driverIds.Contains(d.Id)).ToListAsync(ct)).ToDictionary(d => d.Id);

        return deliveries.Select(d =>
        {
            var order = orders[d.OrderId];
            var facts = DeliveryFactsComposer.Compose(d, order);
            var driverName = d.DriverId is not null && drivers.TryGetValue(d.DriverId, out var driver) ? driver.Name : d.DriverNameAtHandover;
            return new DeliveryDto(d.Id, order.Id, order.OrderNumber, d.Status, d.DriverId, driverName,
                facts.AmountToCollect.Piastres, facts.OrderTotal.Piastres, order.PaymentMethod, order.IsPaid, d.ShiftId, d.CreatedAtUtc,
                order.CustomerName, order.CustomerPhone, order.DeliveryArea, order.DeliveryAddress, order.ElectronicPaymentStatus);
        }).ToList();
    }

    public async Task<DeliveryDto> GetOneAsync(string deliveryId, CancellationToken ct = default)
    {
        var delivery = await _db.Deliveries.AsNoTracking().FirstOrDefaultAsync(d => d.Id == deliveryId, ct)
            ?? throw new InvalidOperationException("طلب الدليفري غير موجود.");
        var order = await _db.Orders.AsNoTracking().FirstAsync(o => o.Id == delivery.OrderId, ct);
        var facts = DeliveryFactsComposer.Compose(delivery, order);
        string? driverName = null;
        if (delivery.DriverId is not null)
        {
            var driver = await _db.Drivers.AsNoTracking().FirstOrDefaultAsync(d => d.Id == delivery.DriverId, ct);
            driverName = driver?.Name ?? delivery.DriverNameAtHandover;
        }
        return new DeliveryDto(delivery.Id, order.Id, order.OrderNumber, delivery.Status, delivery.DriverId, driverName,
            facts.AmountToCollect.Piastres, facts.OrderTotal.Piastres, order.PaymentMethod, order.IsPaid, delivery.ShiftId, delivery.CreatedAtUtc,
            order.CustomerName, order.CustomerPhone, order.DeliveryArea, order.DeliveryAddress, order.ElectronicPaymentStatus);
    }

    public async Task<List<DeliveryEventDto>> GetTimelineAsync(string deliveryId, CancellationToken ct = default) =>
        await _db.DeliveryEvents.AsNoTracking().Where(e => e.DeliveryId == deliveryId).OrderBy(e => e.CreatedAtUtc)
            .Select(e => new DeliveryEventDto(e.Type, e.Reason, e.AmountPiastres, e.Actor, e.Approver, e.CreatedAtUtc))
            .ToListAsync(ct);

    /// <summary>Ported from driverAccountView + driverOperationalStatus in
    /// lib/delivery-domain.mjs. Read-only (no locks) - reuses the exact same
    /// DeliveryRules.BuildDriverSettlementScope aggregation SettleDriverCustodyHandler's own
    /// mutation path uses, so a caller previewing "can this driver be settled?" always sees the
    /// identical scope the settlement command itself would compute.</summary>
    public async Task<DriverAccountDto> GetDriverAccountAsync(string driverId, CancellationToken ct = default)
    {
        _ = await _db.Drivers.AsNoTracking().FirstOrDefaultAsync(d => d.Id == driverId, ct)
            ?? throw new InvalidOperationException("السائق غير موجود.");

        var deliveryEntities = await _db.Deliveries.AsNoTracking()
            .Where(d => d.DriverId == driverId && d.Status != nameof(DeliveryStatus.Settled) && d.Status != nameof(DeliveryStatus.Cancelled))
            .ToListAsync(ct);
        var orderIds = deliveryEntities.Select(d => d.OrderId).ToList();
        var orders = orderIds.Count == 0 ? new List<OrderEntity>() : await _db.Orders.AsNoTracking().Where(o => orderIds.Contains(o.Id)).ToListAsync(ct);
        var ordersById = orders.ToDictionary(o => o.Id);
        var facts = deliveryEntities.Select(d => DeliveryFactsComposer.Compose(d, ordersById[d.OrderId])).ToList();

        var custodyEntities = await _db.DriverCustodies.AsNoTracking()
            .Where(c => c.DriverId == driverId && c.Status != nameof(CustodyStatus.Settled)).ToListAsync(ct);
        var custodies = custodyEntities.Select(DeliveryFactsComposer.ToDriverCustody).ToList();

        var scope = DeliveryRules.BuildDriverSettlementScope(driverId, facts, custodies);
        var cashCustodyPiastres = scope.UnsettledCustodies.Sum(c => c.Collected.Piastres);
        var failedOrReturnedUnsettled = scope.ResolvedDeliveries.Count(d => d.Status != DeliveryStatus.Delivered);
        var carried = await DriverBalances.CarriedForDriverAsync(_db, driverId, ct);

        // No separate "trip" object exists in this per-order model (see DriverOperationalStatus's
        // own doc comment) - status is derived directly from the driver's own active/resolved
        // delivery statuses instead of a trip.status field.
        var operationalStatus =
            custodies.Any(c => c.Collected.IsPositive) ? DriverOperationalStatus.SettlementPending
            : scope.ActiveDeliveries.Any(d => d.Status == DeliveryStatus.OutForDelivery) ? DriverOperationalStatus.Out
            : scope.ResolvedDeliveries.Any(d => d.Status == DeliveryStatus.Returned) ? DriverOperationalStatus.Returning
            : scope.ActiveDeliveries.Count > 0 ? DriverOperationalStatus.Assigned
            // Ended orders not settled yet: failed or prepaid ones leave no money on him, and he is still not clear.
            : scope.ResolvedDeliveries.Count > 0 || carried != 0 ? DriverOperationalStatus.SettlementPending
            : DriverOperationalStatus.Available;

        var driverSettlements = await _db.DriverSettlements.AsNoTracking()
            .Where(s => s.DriverId == driverId).OrderByDescending(s => s.CreatedAtUtc).ToListAsync(ct);

        var pendingFees = DriverSettlementRules.FeeEntitlement(scope.ResolvedDeliveries).Piastres;

        return new DriverAccountDto(
            driverId, operationalStatus, DescribeOperationalStatus(operationalStatus),
            scope.ActiveDeliveries.Count, scope.ResolvedDeliveries.Count, failedOrReturnedUnsettled,
            scope.GrossOrderValue.Piastres, scope.PrepaidValue.Piastres, cashCustodyPiastres,
            CanSettle: scope.ActiveDeliveries.Count == 0 && (scope.ResolvedDeliveries.Count > 0 || carried != 0),
            BlockingOrders: scope.ActiveDeliveries.Select(d => new BlockingOrderDto(d.Id, d.OrderId, d.OrderNumber ?? d.OrderId, d.Status.ToString())).ToList(),
            AllTimeSettledOrderCount: driverSettlements.Sum(s => s.OrderCount),
            AllTimeSettledCashPiastres: driverSettlements.Sum(s => s.ActualPiastres),
            LastSettlementAtUtc: driverSettlements.Count == 0 ? null : driverSettlements[0].CreatedAtUtc,
            CarriedBalancePiastres: carried, PendingFeesPiastres: pendingFees,
            NetDuePiastres: carried + cashCustodyPiastres - pendingFees);
    }

    /// <summary>One driver's figures for "business day / last 7 days / month / custom period". Orders count on
    /// their own business day (as in the driver daily statement), so a night past midnight stays one day, and
    /// delivered can never exceed assigned. A settlement counts on the business day of the shift that received it.
    /// "day" is the latest business day, open or closed. See DriverStatisticsDto for the fields that stay
    /// all-time on purpose.</summary>
    public async Task<DriverStatisticsDto> GetDriverStatisticsAsync(
        string driverId, string? period, DateOnly? fromDate, DateOnly? toDate, CancellationToken ct = default)
    {
        var driver = await _db.Drivers.AsNoTracking().FirstOrDefaultAsync(d => d.Id == driverId, ct)
            ?? throw new InvalidOperationException("السائق غير موجود.");

        var current = await _db.BusinessDays.AsNoTracking()
            .OrderByDescending(d => d.BusinessDate).Select(d => (DateOnly?)d.BusinessDate).FirstOrDefaultAsync(ct)
            ?? BusinessClock.Today();
        var (first, last) = period switch
        {
            "last7" => (current.AddDays(-6), current),
            "month" => (new DateOnly(current.Year, current.Month, 1), current),
            "custom" => (fromDate ?? current, toDate ?? current),
            _ => (current, current),
        };
        if (last < first) (first, last) = (last, first);

        var days = _db.BusinessDays.AsNoTracking().Where(d => d.BusinessDate >= first && d.BusinessDate <= last);
        var dayIds = await days.Select(d => d.Id).ToListAsync(ct);

        var deliveries = await _db.Deliveries.AsNoTracking().Where(d => d.DriverId == driverId).ToListAsync(ct);
        var orderIdsInRange = (await (from d in _db.Deliveries.AsNoTracking()
                                      join o in _db.Orders.AsNoTracking() on d.OrderId equals o.Id
                                      where d.DriverId == driverId && o.BusinessDayId != null && dayIds.Contains(o.BusinessDayId)
                                      select o.Id).ToListAsync(ct)).ToHashSet();
        var inRange = deliveries.Where(d => orderIdsInRange.Contains(d.OrderId)).ToList();
        var assigned = inRange.Where(d => d.AssignedAtUtc is not null).ToList();
        var delivered = inRange.Where(d => d.DeliveredAtUtc is not null).ToList();
        var failed = inRange.Count(d => d.FailedAtUtc is not null);
        var returned = inRange.Count(d => d.ReturnedAtUtc is not null);

        var deliveredOrderIds = delivered.Select(d => d.OrderId).ToList();
        var orderValue = deliveredOrderIds.Count == 0 ? 0
            : await _db.Orders.AsNoTracking().Where(o => deliveredOrderIds.Contains(o.Id)).SumAsync(o => (long?)o.TotalPiastres, ct) ?? 0;
        var cashCollected = delivered.Sum(d => d.CollectedAmountPiastres ?? 0);

        var custody = await _db.DriverCustodies.AsNoTracking()
            .Where(c => c.DriverId == driverId && c.Status != nameof(CustodyStatus.Settled))
            .SumAsync(c => (long?)c.CollectedPiastres, ct) ?? 0;

        var settlements = await _db.DriverSettlements.AsNoTracking().Where(s => s.DriverId == driverId).ToListAsync(ct);
        var shiftIds = settlements.Where(s => s.ShiftId != null).Select(s => s.ShiftId!).ToList();
        var shiftsInRange = (await _db.Shifts.AsNoTracking()
            .Where(s => shiftIds.Contains(s.Id)
                && ((s.BusinessDayId != null && dayIds.Contains(s.BusinessDayId))
                    || (s.BusinessDayId == null && s.BusinessDate >= first && s.BusinessDate <= last)))
            .Select(s => s.Id).ToListAsync(ct)).ToHashSet();
        // A settlement written before settlements carried a shift falls back to its own Cairo date.
        var settlementsInRange = settlements.Where(s => s.ShiftId is { } shift ? shiftsInRange.Contains(shift)
            : BusinessClock.BusinessDate(s.CreatedAtUtc) >= first && BusinessClock.BusinessDate(s.CreatedAtUtc) <= last).ToList();

        var durations = delivered
            .Where(d => d.OutForDeliveryAtUtc is not null && d.DeliveredAtUtc is not null)
            .Select(d => (d.DeliveredAtUtc!.Value - d.OutForDeliveryAtUtc!.Value).TotalMinutes)
            .Where(m => m >= 0).ToList();
        long? averageMinutes = durations.Count == 0 ? null : (long)Math.Round(durations.Average());

        var lastOrderAtUtc = deliveries.Where(d => d.AssignedAtUtc is not null)
            .Select(d => d.AssignedAtUtc!.Value).DefaultIfEmpty().Max();

        return new DriverStatisticsDto(
            driverId, driver.Name, assigned.Count, delivered.Count, failed, returned,
            orderValue, cashCollected, custody,
            settlementsInRange.Count,
            settlementsInRange.Sum(s => Math.Max(0, -s.DifferencePiastres)),
            settlementsInRange.Sum(s => Math.Max(0, s.DifferencePiastres)),
            averageMinutes,
            lastOrderAtUtc == default ? null : lastOrderAtUtc,
            settlements.Count == 0 ? null : settlements.Max(s => s.CreatedAtUtc),
            first, last);
    }

    /// <summary>
    /// UI-REQ-001: one driver's statement for one business day (see DriverStatementOrder for which
    /// orders and what every figure means). Attribution is by the order's own business day, never by a
    /// delivery timestamp, so orders around midnight land where their sale was made; and by the driver
    /// currently holding the delivery. The same result feeds the screen and both prints.
    /// </summary>
    public async Task<Falah.Application.Delivery.DriverDailyStatementDto> GetDriverDailyStatementAsync(
        string driverId, DateOnly businessDate, string? paymentFilter, CancellationToken ct = default)
    {
        var driver = await _db.Drivers.AsNoTracking().FirstOrDefaultAsync(d => d.Id == driverId, ct)
            ?? throw new InvalidOperationException("السائق غير موجود.");
        var filter = string.IsNullOrWhiteSpace(paymentFilter) ? "all" : paymentFilter.Trim().ToLowerInvariant();
        if (!DriverStatementRules.PaymentFilters.Contains(filter)) throw new ArgumentException("طريقة الدفع غير معروفة.");

        var dayIds = await _db.BusinessDays.AsNoTracking().Where(d => d.BusinessDate == businessDate).Select(d => d.Id).ToListAsync(ct);
        var pairs = await (from d in _db.Deliveries.AsNoTracking()
                           join o in _db.Orders.AsNoTracking() on d.OrderId equals o.Id
                           where d.DriverId == driverId && o.BusinessDayId != null && dayIds.Contains(o.BusinessDayId)
                           select new { Delivery = d, Order = o }).ToListAsync(ct);

        var deliveryIds = pairs.Select(p => p.Delivery.Id).ToList();
        var reassignments = await _db.DeliveryReassignments.AsNoTracking()
            .Where(r => deliveryIds.Contains(r.DeliveryId) && r.NewDriverId == driverId).ToListAsync(ct);

        var rows = new List<DriverStatementOrder>();
        foreach (var p in pairs.OrderBy(p => p.Order.CreatedAtUtc))
        {
            var o = p.Order;
            var d = p.Delivery;
            if (!DriverStatementRules.MatchesPaymentFilter(o.PaymentMethod, filter)) continue;
            var facts = DeliveryFactsComposer.Compose(d, o);
            var cancelled = o.Status == "cancelled" || d.Status == nameof(DeliveryStatus.Cancelled);
            // A voided order owes the driver nothing to collect and nobody prepaid it; it is listed, not counted.
            var cashToCollect = cancelled ? 0
                : DeliveryRules.DeliveryCashResponsibility(facts.PaymentMethod, facts.PaymentAlreadySettled, facts.AmountToCollect).Piastres;
            var from = reassignments.Where(r => r.DeliveryId == d.Id).OrderByDescending(r => r.ChangedAtUtc).FirstOrDefault();
            var address = !string.IsNullOrWhiteSpace(o.DeliveryAddress) ? o.DeliveryAddress
                : DeliveryRules.ComposeDeliveryAddress(o.DeliveryArea, o.DeliveryStreet, o.DeliveryBuilding, o.DeliveryFloor, o.DeliveryApartment, o.DeliveryLandmark);
            rows.Add(new DriverStatementOrder(
                // Settlement moves a delivery to "Settled"; the outcome it settled is kept from its own timestamps,
                // so a failed or returned delivery still says so after the driver is settled.
                o.Id, o.OrderNumber, o.CreatedAtUtc, o.CustomerName, o.CustomerPhone, address, o.PaymentMethod,
                d.FailedAtUtc is not null ? nameof(DeliveryStatus.Failed) : d.ReturnedAtUtc is not null ? nameof(DeliveryStatus.Returned)
                    : d.DeliveredAtUtc is not null ? nameof(DeliveryStatus.Delivered) : d.Status,
                FoodSalesPiastres: o.TotalPiastres - o.DeliveryFeePiastres,
                DeliveryFeePiastres: o.DeliveryFeePiastres,
                OrderTotalPiastres: o.TotalPiastres,
                RefundedPiastres: o.RefundAmountPiastres,
                PrepaidPiastres: cancelled ? 0 : Math.Max(0, o.TotalPiastres - o.RefundAmountPiastres - cashToCollect),
                CashToCollectPiastres: cashToCollect,
                CollectedPiastres: d.CollectedAmountPiastres ?? 0,
                // Settled means settled WITH THE DRIVER. A failed cash order's custody closes at zero the moment it fails,
                // and reading that said «مُسوّى» about an order the day was still waiting on (restaurant, 2026-12-04).
                CustodySettled: d.SettledAtUtc is not null,
                ReassignedFromName: from?.OldDriverName,
                Cancelled: cancelled));
        }

        return new Falah.Application.Delivery.DriverDailyStatementDto(
            driver.Id, driver.Name, businessDate, filter, rows, DriverStatementRules.Totals(rows), DateTimeOffset.UtcNow);
    }

    /// <summary>The status in words. DriverOperationalStatus serialises as a bare integer, so a
    /// screen binding straight to it showed "0" to a supervisor. Written once here rather than
    /// re-derived in every client that displays a driver.</summary>
    private static string DescribeOperationalStatus(Falah.Application.Delivery.DriverOperationalStatus status) => status switch
    {
        Falah.Application.Delivery.DriverOperationalStatus.Available => "متاح",
        Falah.Application.Delivery.DriverOperationalStatus.Out => "بالخارج",
        Falah.Application.Delivery.DriverOperationalStatus.Returning => "في طريق العودة",
        Falah.Application.Delivery.DriverOperationalStatus.Assigned => "مُسند إليه طلب",
        Falah.Application.Delivery.DriverOperationalStatus.SettlementPending => "بانتظار التسوية",
        _ => status.ToString(),
    };
}
