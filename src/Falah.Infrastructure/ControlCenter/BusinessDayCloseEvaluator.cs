namespace Falah.Infrastructure.ControlCenter;

using Falah.Domain.BusinessDay;
using Falah.Domain.Delivery;
using Falah.Domain.Financial;
using Falah.Infrastructure.Persistence;
using Falah.Infrastructure.Persistence.Entities;
using Falah.Infrastructure.Shifts;
using Microsoft.EntityFrameworkCore;

/// <summary>Gathers every input BusinessDayRules.EvaluateCloseBlockers needs, straight from
/// persisted rows - shared by the actual close command and a read-only preview endpoint, so "why
/// can't I close" always reflects EXACTLY the same computation the close attempt itself will run.
///
/// Two of the reference app's own inputs are hardcoded true here, deliberately: PersistenceHealthy
/// and WriterOwned both existed to detect a corrupt/contested browser localStorage writer in the
/// original single-tab architecture - this system's persistence is a real SQL Server transaction per
/// request, with no "which tab owns the writer lock" concept, so there is nothing meaningful to
/// check; if the database itself were unreachable, this very query would already have thrown before
/// reaching the point of evaluating blockers at all. DeliveryTrips is always empty because this
/// system's Delivery slice deliberately has no separate "trip" concept - dispatch is per-order (see
/// the Delivery slice's own note) - so UNSETTLED_DELIVERY_TRIP can never fire here; unsettled
/// custody is still fully covered by its own direct check below.</summary>
public static class BusinessDayCloseEvaluator
{
    public static async Task<IReadOnlyList<CloseBlocker>> EvaluateAsync(FalahDbContext db, BusinessDayEntity day, CancellationToken ct)
    {
        // PERF-0003 (2026-11-22): only rows that can block a close are read. EvaluateCloseBlockers looks at
        // open shifts, unsettled custodies and incomplete journal entries alone, so loading the whole
        // history to discard the closed ones changed nothing but the time the close took.
        var shifts = await db.Shifts.AsNoTracking().Where(s => s.Status != "Closed").Select(s => new { s.Id, s.Status }).ToListAsync(ct);
        var driverCustodies = await db.DriverCustodies.AsNoTracking().Where(c => c.Status != nameof(CustodyStatus.Settled))
            .Select(c => new { c.Id, c.Status }).ToListAsync(ct);
        var journalEntries = await db.FinancialJournalEntries.AsNoTracking().Where(j => j.Status != "Complete")
            .Select(j => new { j.IdempotencyKey, j.Status }).ToListAsync(ct);
        var pendingElectronicOrderIds = await db.Orders.AsNoTracking()
            .Where(o => o.ElectronicPaymentStatus == "pending").Select(o => o.Id).ToListAsync(ct);   // stored lower-case (OrderEnumMapping.ToWireString)
        var uncollectedPickups = await db.Orders.AsNoTracking()
            .Where(o => o.AwaitingCollection && o.Status != "cancelled").Select(o => new { o.Id, o.OrderNumber }).ToListAsync(ct);
        // D4 (owner, 2026-11-24). A delivery of a cancelled order that never left with a driver is no longer anyone's
        // work (one left on the board by a transfer cancelled before D2 would otherwise hold every day shut).
        var unfinishedDeliveries = await (from d in db.Deliveries.AsNoTracking()
                                          join o in db.Orders.AsNoTracking() on d.OrderId equals o.Id
                                          where d.Status != nameof(DeliveryStatus.Settled) && d.Status != nameof(DeliveryStatus.Cancelled)
                                                && !(o.Status == "cancelled" && d.DriverId == null)
                                          orderby o.SequenceNumber
                                          select new { d.Id, o.OrderNumber, d.Status }).ToListAsync(ct);

        var closingItems = await db.ChecklistItems.AsNoTracking()
            .Where(i => i.Phase == "Closing" && i.Active && i.Required).ToListAsync(ct);
        var completions = await db.ChecklistCompletions.AsNoTracking().Where(c => c.BusinessDayId == day.Id).ToListAsync(ct);
        var requiredChecklist = closingItems
            .Select(i => (i.Id, i.Label, completions.Any(c => c.ItemId == i.Id && c.Completed)))
            .ToList();

        var reconciliationChecks = await ComputeReconciliationChecksAsync(db, day, ct);

        var inputs = new BusinessDayRules.CloseBlockerInputs(
            Shifts: shifts.Select(s => (s.Id, s.Status == "Closed")).ToList(),
            DeliveryTrips: Array.Empty<(string, bool)>(),
            DriverCustodies: driverCustodies.Select(c => (c.Id, c.Status == nameof(CustodyStatus.Settled))).ToList(),
            JournalEntries: journalEntries.Select(j => (j.IdempotencyKey, j.Status == "Complete")).ToList(),
            Orders: pendingElectronicOrderIds.Select(id => (id, true)).ToList(),
            PersistenceHealthy: true,
            WriterOwned: true,
            RequiredChecklist: requiredChecklist,
            ReconciliationChecks: reconciliationChecks,
            DriverBalances: (await Falah.Infrastructure.Delivery.DriverBalances.OpenAsync(db, ct))
                .Select(b => (b.DriverId, b.CarriedPiastres)).ToList(),
            UncollectedPickups: uncollectedPickups.Select(p => (p.Id, p.OrderNumber)).ToList(),
            UnfinishedDeliveries: unfinishedDeliveries.Select(d => (d.Id, d.OrderNumber, d.Status)).ToList());

        return await NameTheBlockersAsync(db, BusinessDayRules.EvaluateCloseBlockers(inputs), ct);
    }

    /// <summary>
    /// Owner, 2026-12-02: a blocker that only says «يوجد طلب بانتظار تأكيد تحويل» sends the owner hunting for it. The rule's own message
    /// stays in the domain; here each blocker that points at something is given its name - the order's number and amount, the driver,
    /// the shift - so the screen can say exactly what to resolve. Shared by the preview and the close command, like the blockers.
    /// </summary>
    private static async Task<IReadOnlyList<CloseBlocker>> NameTheBlockersAsync(
        FalahDbContext db, IReadOnlyList<CloseBlocker> blockers, CancellationToken ct)
    {
        if (blockers.Count == 0) return blockers;
        static string Egp(long piastres) => $"{piastres / 100m:0.##} ج";
        List<string> Ids(string code) => blockers.Where(b => b.Code == code).Select(b => b.EntityId).ToList();

        var shiftIds = Ids("OPEN_SHIFT");
        var shifts = shiftIds.Count == 0 ? new() : await db.Shifts.AsNoTracking().Where(s => shiftIds.Contains(s.Id))
            .Select(s => new { s.Id, s.ShiftName, s.OpenedByUserId }).ToDictionaryAsync(s => s.Id, ct);
        var openers = shifts.Count == 0 ? new() : await db.Users.AsNoTracking()
            .Where(u => shifts.Values.Select(s => s.OpenedByUserId).Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Name, ct);

        var pendingIds = Ids("PENDING_ELECTRONIC_PAYMENT");
        var pending = pendingIds.Count == 0 ? new() : await db.Orders.AsNoTracking().Where(o => pendingIds.Contains(o.Id))
            .Select(o => new { o.Id, o.OrderNumber, o.ElectronicPaymentMethod, o.ElectronicPaymentAmountPiastres, o.TotalPiastres }).ToDictionaryAsync(o => o.Id, ct);

        var custodyIds = Ids("UNSETTLED_DRIVER_CUSTODY");
        var custodies = custodyIds.Count == 0 ? new() : await (from c in db.DriverCustodies.AsNoTracking()
                                                               join o in db.Orders.AsNoTracking() on c.OrderId equals o.Id
                                                               where custodyIds.Contains(c.Id)
                                                               select new { c.Id, c.DriverId, o.OrderNumber, c.ExpectedPiastres }).ToDictionaryAsync(c => c.Id, ct);

        // A pickup the customer already paid part of (edited upwards after paying): the balance is what is owed, and it cannot be "cancelled".
        var pickupIds = Ids("UNCOLLECTED_PICKUP");
        var partlyPaid = pickupIds.Count == 0 ? new() : await db.Orders.AsNoTracking()
            .Where(o => pickupIds.Contains(o.Id) && o.AmountPaidPiastres - o.ChangeDuePiastres > 0)
            .Select(o => new { o.Id, o.OrderNumber, o.TotalPiastres, Paid = o.AmountPaidPiastres - o.ChangeDuePiastres }).ToDictionaryAsync(o => o.Id, ct);

        var deliveryIds = Ids("UNFINISHED_DELIVERY");
        var deliveries = deliveryIds.Count == 0 ? new() : await db.Deliveries.AsNoTracking().Where(d => deliveryIds.Contains(d.Id) && d.DriverId != null)
            .Select(d => new { d.Id, DriverId = d.DriverId! }).ToDictionaryAsync(d => d.Id, d => d.DriverId, ct);
        var driverIds = custodies.Values.Select(c => c.DriverId).Concat(Ids("UNSETTLED_DRIVER_BALANCE")).Concat(deliveries.Values).Distinct().ToList();
        var drivers = driverIds.Count == 0 ? new() : await db.Drivers.AsNoTracking().Where(d => driverIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, d => d.Name, ct);

        return blockers.Select(b =>
        {
            switch (b.Code)
            {
                case "OPEN_SHIFT" when shifts.TryGetValue(b.EntityId, out var shift):
                    var who = openers.TryGetValue(shift.OpenedByUserId, out var name) ? $" ({name})" : "";
                    return b with { Message = $"وردية «{shift.ShiftName}»{who} لسه مفتوحة. اقفلها." };
                case "PENDING_ELECTRONIC_PAYMENT" when pending.TryGetValue(b.EntityId, out var order):
                    var method = string.Equals(order.ElectronicPaymentMethod, "wallet", StringComparison.OrdinalIgnoreCase) ? "محفظة" : "إنستاباي";
                    return b with { Message = $"تحويل {method} لسه ما اتأكدش: طلب {order.OrderNumber} - {Egp(order.ElectronicPaymentAmountPiastres ?? order.TotalPiastres)}. أكّده أو الغيه." };
                case "UNSETTLED_DRIVER_CUSTODY" when custodies.TryGetValue(b.EntityId, out var custody):
                    var driver = drivers.TryGetValue(custody.DriverId, out var driverName) ? driverName : "سائق";
                    return b with { Message = $"عهدة السائق {driver} على طلب {custody.OrderNumber} ({Egp(custody.ExpectedPiastres)}) لسه ما اتسوّتش. سوّيها." };
                case "UNCOLLECTED_PICKUP" when partlyPaid.TryGetValue(b.EntityId, out var part):
                    return b with { Message = $"طلب الاستلام {part.OrderNumber} اتدفع منه {Egp(part.Paid)} وفاضل {Egp(Math.Max(0, part.TotalPiastres - part.Paid))}. حصّل الباقي من العميل أو رجّع الأصناف لقيمة اللي اتدفع." };
                // Whose account to open (restaurant, 2026-12-04): the order number alone did not say which driver still holds it.
                case "UNFINISHED_DELIVERY" when deliveries.TryGetValue(b.EntityId, out var holder) && drivers.TryGetValue(holder, out var holderName):
                    return b with { Message = $"{b.Message} السائق: {holderName} - من «قائمة الانتظار» دوس على اسمه، وبعدين «تسوية العهدة» (حتى لو المبلغ صفر - ولازم وردية مفتوحة)." };
                case "UNSETTLED_DRIVER_BALANCE" when drivers.TryGetValue(b.EntityId, out var balanceDriver):
                    return b with { Message = $"السائق {balanceDriver}: {b.Message}" };
                default:
                    return b;
            }
        }).ToList();
    }

    /// <summary>Defensive checks only - every one of these should be structurally impossible given
    /// the unique indexes and gates already enforced elsewhere in this codebase (a unique
    /// IdempotencyKey index, protected-balance asserts on every withdrawal, the shift-close
    /// discrepancy-approval gate). They exist so that IF one of those upstream invariants is ever
    /// violated, a business day can never close over it silently.</summary>
    private static async Task<List<(string Code, bool Critical)>> ComputeReconciliationChecksAsync(FalahDbContext db, BusinessDayEntity day, CancellationToken ct)
    {
        var checks = new List<(string, bool)>();

        var duplicateKeyExists = await db.TreasuryMovements.AsNoTracking()
            .GroupBy(m => m.IdempotencyKey).Where(g => g.Count() > 1).AnyAsync(ct);
        checks.Add(("DUPLICATE_IDEMPOTENCY_KEY", duplicateKeyExists));

        // Summed by SQL Server, not by loading every posted movement into this process (PERF-0003).
        var posted = db.TreasuryMovements.AsNoTracking().Where(m => m.Status == nameof(MovementStatus.Posted));
        foreach (var accountId in TreasuryAccounts.Protected)
        {
            var inflow = await posted.Where(m => m.DestinationAccountId == accountId).SumAsync(m => (long?)m.AmountPiastres, ct) ?? 0;
            var outflow = await posted.Where(m => m.SourceAccountId == accountId).SumAsync(m => (long?)m.AmountPiastres, ct) ?? 0;
            checks.Add(($"NEGATIVE_PROTECTED_BALANCE:{accountId}", inflow - outflow < 0));
        }

        var threshold = await Falah.Infrastructure.Shifts.PrepareShiftCloseHandler.ReadDiscrepancyThresholdAsync(db, ct);
        var unauthorizedDrawerMismatch = await Falah.Infrastructure.BusinessDay.BusinessDayShifts.Of(db.Shifts.AsNoTracking(), day)
            .Where(s => s.CashDifferencePiastres != null && s.DifferenceAuthorizedBy == null)
            .AnyAsync(s => s.CashDifferencePiastres! > threshold || s.CashDifferencePiastres! < -threshold, ct);
        checks.Add(("DRAWER_RECONCILIATION", unauthorizedDrawerMismatch));

        return checks;
    }
}
