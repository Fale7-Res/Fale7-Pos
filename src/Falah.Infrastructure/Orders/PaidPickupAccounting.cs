namespace Falah.Infrastructure.Orders;

using System.Text.Json;
using Falah.Application.Reports;
using Falah.Domain.Common;
using Falah.Domain.Financial;
using Falah.Domain.Orders;
using Falah.Domain.Reports;
using Falah.Infrastructure.BusinessDay;
using Falah.Infrastructure.Persistence;
using Falah.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Keeps a paid pickup's original sale on its original shift/day and records any extra amount when
/// it is actually collected. The records live in the append-only audit log so this does not rewrite
/// or reset a restaurant database.
/// </summary>
internal static class PaidPickupAccounting
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General);
    public const string BaseIdPrefix = "audit-paid-pickup-base-";
    public const string CollectionIdPrefix = "audit-paid-pickup-collection-";

    internal sealed record Baseline(
        long TotalPiastres, long SubtotalPiastres, long TaxableBasePiastres, long TaxAmountPiastres,
        long DiscountPiastres, long CompAmountPiastres, long OfferValuePiastres,
        string PaymentMethod, string? SplitPaymentsJson, long AmountPaidPiastres, long ChangeDuePiastres,
        string? ElectronicPaymentMethod, string? ElectronicPaymentProvider, long? ElectronicPaymentAmountPiastres,
        string? ElectronicPaymentStatus);

    internal sealed record Adjustment(
        long TotalPiastres, long TaxableBasePiastres, long TaxAmountPiastres,
        long DiscountPiastres, long CompAmountPiastres, long OfferValuePiastres,
        long CashPiastres, long CardPiastres, long InstaPayPiastres, long WalletPiastres,
        long PendingElectronicPiastres, string? PendingElectronicMethod);

    /// <summary>One collected balance of an edited paid pickup: when and in which shift it was taken, which order and request
    /// it belongs to, and what it adds to the sale.</summary>
    internal sealed record AdjustmentRow(DateTimeOffset TimestampUtc, string? ShiftId, string? OrderId, string RequestId, Adjustment Value);

    public static string BaseId(string orderId) => $"{BaseIdPrefix}{orderId}";
    public static string CollectionId(string requestId) => $"{CollectionIdPrefix}{requestId}";

    /// <summary>
    /// Review 2026-12-02: the orders a sales figure counts. An order that awaits collection normally has not been sold yet - but
    /// a paid pickup edited upwards also awaits (its balance) while its original sale, still on its first shift and day, is real
    /// and already in the drawer. Dropping it made it vanish from every report until the balance was collected.
    /// </summary>
    public static readonly System.Linq.Expressions.Expression<Func<OrderEntity, bool>> CountsAsSale =
        o => !o.AwaitingCollection || o.AmountPaidPiastres - o.ChangeDuePiastres > 0;

    /// <summary>The treasury movement keys the collection of one balance posted ("sale-collect-{request}" and, for a split,
    /// "sale-collect-{request}-{n}") - the money of the balance, as opposed to the original sale's.</summary>
    public static bool IsBalanceMovement(string idempotencyKey, IEnumerable<AdjustmentRow> adjustments) =>
        adjustments.Any(a => idempotencyKey == $"sale-collect-{a.RequestId}" || idempotencyKey.StartsWith($"sale-collect-{a.RequestId}-", StringComparison.Ordinal));

    public static Baseline FromOrder(OrderEntity order) => new(
        order.TotalPiastres, order.SubtotalPiastres, order.TaxableBasePiastres, order.TaxAmountPiastres,
        order.DiscountPiastres, order.CompAmountPiastres,
        order.Items.Sum(i => Math.Max(0, i.ListUnitPricePiastres - i.UnitPricePiastres) * i.Quantity),
        order.PaymentMethod, order.SplitPaymentsJson, order.AmountPaidPiastres, order.ChangeDuePiastres,
        order.ElectronicPaymentMethod, order.ElectronicPaymentProvider, order.ElectronicPaymentAmountPiastres,
        order.ElectronicPaymentStatus);

    public static Adjustment Difference(Baseline before, OrderEntity after, CheckoutRules.CollectionPlan collection,
        long amountDuePiastres)
    {
        var legs = collection.PaymentMethod == PaymentMethod.Multi && collection.SplitPayments is { } split
            ? split
            : new[] { new PaymentSplit(collection.PaymentMethod, Money.FromPiastres(amountDuePiastres)) };
        long Sum(PaymentMethod method) => legs.Where(l => l.Method == method).Sum(l => l.Amount.Piastres);
        return new Adjustment(
            after.TotalPiastres - before.TotalPiastres,
            after.TaxableBasePiastres - before.TaxableBasePiastres,
            after.TaxAmountPiastres - before.TaxAmountPiastres,
            after.DiscountPiastres - before.DiscountPiastres,
            after.CompAmountPiastres - before.CompAmountPiastres,
            after.Items.Sum(i => Math.Max(0, i.ListUnitPricePiastres - i.UnitPricePiastres) * i.Quantity) - before.OfferValuePiastres,
            Sum(PaymentMethod.Cash), Sum(PaymentMethod.Card),
            collection.ElectronicLeg is { Method: PaymentMethod.InstaPay, Status: ElectronicPaymentStatus.Pending } ? 0 : Sum(PaymentMethod.InstaPay),
            collection.ElectronicLeg is { Method: PaymentMethod.Wallet, Status: ElectronicPaymentStatus.Pending } ? 0 : Sum(PaymentMethod.Wallet),
            collection.ElectronicLeg is { Status: ElectronicPaymentStatus.Pending } electronic ? electronic.Amount.Piastres : 0,
            collection.ElectronicLeg is { Status: ElectronicPaymentStatus.Pending } pending ? pending.Method.ToWireString() : null);
    }

    public static async Task<Dictionary<string, Baseline>> LoadBaselinesAsync(
        FalahDbContext db, IReadOnlyCollection<string> orderIds, CancellationToken ct)
    {
        if (orderIds.Count == 0) return new();
        var rows = await db.AuditEvents.AsNoTracking()
            .Where(a => orderIds.Contains(a.ReferenceId!) && a.Id.StartsWith(BaseIdPrefix))
            .Select(a => new { a.ReferenceId, a.PreviousValue }).ToListAsync(ct);
        return rows.ToDictionary(r => r.ReferenceId!, r => JsonSerializer.Deserialize<Baseline>(r.PreviousValue!, Json)
            ?? throw new InvalidOperationException($"سجل أساس البيع لطلب {r.ReferenceId} غير صالح."));
    }

    public static async Task<long> ApplyBaselinesAsync(FalahDbContext db, List<OrderEntity> orders, CancellationToken ct)
    {
        var baselines = await LoadBaselinesAsync(db, orders.Select(o => o.Id).ToList(), ct);
        long offerCorrection = 0;
        foreach (var order in orders)
        {
            if (!baselines.TryGetValue(order.Id, out var baseline)) continue;
            var currentOffer = order.Items.Sum(i => Math.Max(0, i.ListUnitPricePiastres - i.UnitPricePiastres) * i.Quantity);
            offerCorrection = checked(offerCorrection + baseline.OfferValuePiastres - currentOffer);
            order.TotalPiastres = baseline.TotalPiastres;
            order.SubtotalPiastres = baseline.SubtotalPiastres;
            order.TaxableBasePiastres = baseline.TaxableBasePiastres;
            order.TaxAmountPiastres = baseline.TaxAmountPiastres;
            order.DiscountPiastres = baseline.DiscountPiastres;
            order.CompAmountPiastres = baseline.CompAmountPiastres;
            order.PaymentMethod = baseline.PaymentMethod;
            order.SplitPaymentsJson = baseline.SplitPaymentsJson;
            order.AmountPaidPiastres = baseline.AmountPaidPiastres;
            order.ChangeDuePiastres = baseline.ChangeDuePiastres;
            order.IsPaid = true;
            order.ElectronicPaymentMethod = baseline.ElectronicPaymentMethod;
            order.ElectronicPaymentProvider = baseline.ElectronicPaymentProvider;
            order.ElectronicPaymentAmountPiastres = baseline.ElectronicPaymentAmountPiastres;
            order.ElectronicPaymentStatus = baseline.ElectronicPaymentStatus;
        }
        return offerCorrection;
    }

    public static async Task<Baseline?> LoadBaselineAsync(FalahDbContext db, string orderId, CancellationToken ct)
    {
        var value = await db.AuditEvents.AsNoTracking()
            .Where(a => a.Id == BaseId(orderId))
            .Select(a => a.PreviousValue).FirstOrDefaultAsync(ct);
        return value is null ? null : JsonSerializer.Deserialize<Baseline>(value, Json)
            ?? throw new InvalidOperationException($"سجل أساس البيع للطلب {orderId} غير صالح.");
    }

    public static long CurrentOfferValue(OrderEntity order) =>
        order.Items.Sum(i => Math.Max(0, i.ListUnitPricePiastres - i.UnitPricePiastres) * i.Quantity);

    /// <param name="range">Keeps the balances taken on those Cairo calendar dates - the calendar-day basis.</param>
    /// <param name="shiftId">Keeps the balances taken in that shift.</param>
    /// <param name="shiftIds">Keeps the balances taken in any of these shifts - the business-day basis (the day's shifts), so a
    /// balance taken after midnight in a shift of the day still belongs to that day.</param>
    public static async Task<List<AdjustmentRow>> LoadAdjustmentsAsync(
        FalahDbContext db, BusinessDateRange? range, string? shiftId, CancellationToken ct,
        IReadOnlyCollection<string>? shiftIds = null)
    {
        var query = db.AuditEvents.AsNoTracking().Where(a => a.Id.StartsWith(CollectionIdPrefix));
        if (!string.IsNullOrEmpty(shiftId)) query = query.Where(a => a.ShiftId == shiftId);
        if (shiftIds is not null) query = query.Where(a => a.ShiftId != null && shiftIds.Contains(a.ShiftId));
        var rows = await query.Select(a => new { a.Id, a.TimestampUtc, a.ShiftId, a.NewValue, a.ReferenceId }).ToListAsync(ct);
        var values = rows.Select(r => (r.TimestampUtc, r.ShiftId, r.ReferenceId, RequestId: r.Id[CollectionIdPrefix.Length..],
                Value: JsonSerializer.Deserialize<Adjustment>(r.NewValue!, Json)
                    ?? throw new InvalidOperationException("سجل زيادة طلب الاستلام غير صالح.")))
            .Where(r => range is null ||
                (BusinessClock.BusinessDate(r.TimestampUtc) >= range.Value.From
                    && BusinessClock.BusinessDate(r.TimestampUtc) <= range.Value.To))
            .ToList();
        var pendingIds = values.Where(r => r.Value.PendingElectronicPiastres > 0 && r.ReferenceId is not null)
            .Select(r => r.ReferenceId!).Distinct().ToList();
        var confirmedMethods = pendingIds.Count == 0
            ? new Dictionary<string, string?>()
            : await db.Orders.AsNoTracking().Where(o => pendingIds.Contains(o.Id))
                .Select(o => new { o.Id, o.ElectronicPaymentMethod, o.ElectronicPaymentStatus })
                .Where(o => o.ElectronicPaymentStatus == "confirmed")
                .ToDictionaryAsync(o => o.Id, o => o.ElectronicPaymentMethod, ct);
        return values.Select(r =>
        {
            var adjustment = r.Value;
            if (r.ReferenceId is not null && confirmedMethods.TryGetValue(r.ReferenceId, out var method)
                && adjustment.PendingElectronicMethod is { } pendingMethod
                && string.Equals(method, pendingMethod, StringComparison.OrdinalIgnoreCase))
            {
                var channel = OrderEnumMapping.ParsePaymentMethod(pendingMethod);
                adjustment = adjustment with
                {
                    InstaPayPiastres = adjustment.InstaPayPiastres + (channel == PaymentMethod.InstaPay ? adjustment.PendingElectronicPiastres : 0),
                    WalletPiastres = adjustment.WalletPiastres + (channel == PaymentMethod.Wallet ? adjustment.PendingElectronicPiastres : 0),
                    PendingElectronicPiastres = 0,
                    PendingElectronicMethod = null,
                };
            }
            return new AdjustmentRow(r.TimestampUtc, r.ShiftId, r.ReferenceId, r.RequestId, adjustment);
        }).ToList();
    }

    public static SalesRules.SalesReport AddToSalesReport(SalesRules.SalesReport report, IEnumerable<AdjustmentRow> rows)
    {
        var values = rows.Select(r => r.Value).ToList();
        long Sum(Func<Adjustment, long> selector) => values.Sum(selector);
        var total = Sum(a => a.TotalPiastres);
        var offer = Sum(a => a.OfferValuePiastres);
        var comps = Sum(a => a.CompAmountPiastres);
        var discount = Sum(a => a.DiscountPiastres);
        var pending = Sum(a => a.PendingElectronicPiastres);
        var net = report.NetSales + Money.FromPiastres(total);
        return report with
        {
            GrossSales = report.GrossSales + Money.FromPiastres(total),
            NetSales = net,
            // The average follows the balance added to the sales (net / orders, as ComputeSalesReport does) - audit 2026-12-02.
            AverageOrderValue = report.OrderCount > 0 ? Money.FromPiastres(net.Piastres / report.OrderCount) : Money.Zero,
            ListSales = report.ListSales + Money.FromPiastres(total + offer + comps + discount),
            OffersValue = report.OffersValue + Money.FromPiastres(offer),
            CompsValue = report.CompsValue + Money.FromPiastres(comps),
            ManualDiscounts = report.ManualDiscounts + Money.FromPiastres(discount),
            PendingElectronicSales = report.PendingElectronicSales + Money.FromPiastres(pending),
            CollectedSales = report.CollectedSales + Money.FromPiastres(total - pending),
            Cash = report.Cash + Money.FromPiastres(Sum(a => a.CashPiastres)),
            Card = report.Card + Money.FromPiastres(Sum(a => a.CardPiastres)),
            InstaPay = report.InstaPay + Money.FromPiastres(Sum(a => a.InstaPayPiastres)),
            Wallet = report.Wallet + Money.FromPiastres(Sum(a => a.WalletPiastres)),
            Pickup = report.Pickup + Money.FromPiastres(total),
        };
    }

    public static (long TaxablePiastres, long TaxPiastres) SumTax(IEnumerable<AdjustmentRow> rows) =>
        (rows.Sum(r => r.Value.TaxableBasePiastres), rows.Sum(r => r.Value.TaxAmountPiastres));
}
