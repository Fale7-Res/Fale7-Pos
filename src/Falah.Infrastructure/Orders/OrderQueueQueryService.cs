namespace Falah.Infrastructure.Orders;

using Falah.Application.Orders;
using Falah.Domain.Delivery;
using Falah.Domain.Printing;
using Falah.Infrastructure.Delivery;
using Falah.Infrastructure.Persistence;
using Falah.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Workflow redesign (owner decision 2026-11-24): the live queue of deliveries and pickups, each with its stage and the
/// one next action that makes sense now. Read-only; every stage is a mapping of records the system already keeps:
///
/// DELIVERY (order + its Delivery row + its print jobs)
///   new        - delivery New/Preparing and the kitchen paper has not reached the printer   → mark_ready (+ print_kitchen beside it)
///   preparing  - delivery New/Preparing, kitchen paper printed                                → mark_ready
///   ready      - delivery Ready                                     → assign, or confirm_transfer while one is pending
///   out        - Assigned / HandedToDriver / OutForDelivery                                    → record_result
///   delivered / failed / returned - outcome recorded; no step here (owner, 2026-11-25: the driver is settled from
///                his account, opened by his name)
///                A cash one that failed or came back voids its order; it stays, with nothing to collect, until its driver is settled.
///   (Settled or Cancelled leave the queue.)
/// PICKUP (order + its print jobs)
///   new / preparing - not handed over (new while its kitchen paper has not reached the printer, which adds print_kitchen
///                beside the main step)                       → collect (unpaid: pay and hand over) or hand_over (paid)
/// A missing kitchen paper never holds an order back - a printer that is off must not stop preparing, dispatching or
/// handing over; it only decides whether a cancellation needs a manager.
///   completed  - handed over during the open business day (shown, no action); older ones leave the queue.
///
/// Cancel is offered only on an unpaid order still at the restaurant - cash with the driver or an unconfirmed transfer
/// on a delivery not yet out; an unpaid or unconfirmed pickup not yet handed over. A paid order is refunded instead.
///
/// «ترحيل» (owner, 2026-11-25, ClearOrderQueueHandler): an order taken up to the last clear of its kind leaves the
/// queue once its cycle has finished (IsFinished); one still in progress stays until it finishes.
/// </summary>
public sealed class OrderQueueQueryService
{
    /// <summary>The audit category a queue clear is recorded under; ReferenceId is the kind ("delivery" / "pickup").</summary>
    public const string ClearCategory = "order_queue_clear";

    private readonly FalahDbContext _db;
    public OrderQueueQueryService(FalahDbContext db) => _db = db;

    /// <summary>The order's cycle is over: nothing is left to do with it on the queue. A delivery whose outcome is
    /// recorded (a paid one that never arrived only once its refund is made); a pickup handed over.</summary>
    public static bool IsFinished(QueueOrderDto q) => q.OrderType == "delivery"
        ? q.Stage is "delivered" or "failed" or "returned" && !q.NeedsRefund
        : q.Stage == "completed";

    public async Task<IReadOnlyList<QueueOrderDto>> ListAsync(CancellationToken ct = default)
    {
        var all = await ListUnclearedAsync(ct);
        var clears = await _db.AuditEvents.AsNoTracking().Where(a => a.Category == ClearCategory && a.ReferenceId != null)
            .GroupBy(a => a.ReferenceId!).Select(g => new { Kind = g.Key, At = g.Max(a => a.TimestampUtc) })
            .ToDictionaryAsync(x => x.Kind, x => x.At, ct);
        if (clears.Count == 0) return all;
        return all.Where(q => !(clears.TryGetValue(q.OrderType, out var at) && q.CreatedAtUtc <= at && IsFinished(q))).ToList();
    }

    private async Task<IReadOnlyList<QueueOrderDto>> ListUnclearedAsync(CancellationToken ct)
    {
        var deliveries = await _db.Deliveries.AsNoTracking()
            .Where(d => d.Status != nameof(DeliveryStatus.Settled) && d.Status != nameof(DeliveryStatus.Cancelled))
            .ToListAsync(ct);
        var deliveryOrderIds = deliveries.Select(d => d.OrderId).ToList();

        var openDayId = await _db.BusinessDays.AsNoTracking()
            .Where(d => d.Status == "Open" || d.Status == "Closing" || d.Status == "Reopened").Select(d => d.Id).FirstOrDefaultAsync(ct);
        // A pickup not handed over yet belongs to the open business day (an unpaid one cannot outlive it - it blocks the
        // close) or to the last 24 hours. Older ones - before handover was recorded at all, or left unmarked - are not
        // shown as waiting forever; one handed over today is shown as completed.
        var since = DateTimeOffset.UtcNow.AddHours(-24);
        var pickups = await _db.Orders.AsNoTracking()
            // A pickup refunded in full leaves the queue like a cancelled one: its money went back, so there is nothing
            // to hand over (HandOverPickupHandler refuses it). A partly refunded one stays.
            .Where(o => o.OrderType == "pickup" && o.Status != "cancelled" && o.Status != "refunded"
                && (o.HandedOverAtUtc == null
                        ? o.AwaitingCollection || (openDayId != null && o.BusinessDayId == openDayId) || o.CreatedAtUtc > since
                        : openDayId != null && o.BusinessDayId == openDayId))
            .ToListAsync(ct);

        var deliveryOrders = deliveryOrderIds.Count == 0 ? new List<OrderEntity>()
            : await _db.Orders.AsNoTracking().Where(o => deliveryOrderIds.Contains(o.Id)).ToListAsync(ct);
        // A cancelled order that never left with a driver is nobody's work. One that did - a cash delivery that failed or came back
        // voids its order - holds the business day open until the driver is settled (BusinessDayCloseEvaluator, the same rule), so it
        // stays here: dropped from the queue it was on no screen at all (restaurant, 2026-12-04).
        var withDriver = deliveries.Where(d => d.DriverId != null).Select(d => d.OrderId).ToHashSet();
        deliveryOrders = deliveryOrders.Where(o => o.Status != "cancelled" || withDriver.Contains(o.Id)).ToList();
        var allOrderIds = deliveryOrders.Select(o => o.Id).Concat(pickups.Select(p => p.Id)).ToList();
        var printed = allOrderIds.Count == 0 ? new HashSet<string>()
            : (await _db.PrintJobs.AsNoTracking()
                .Where(j => allOrderIds.Contains(j.OrderId) && !j.IsReprint
                    && j.Route != nameof(PrintRoute.DriverDispatch) && j.DocumentKind != nameof(PrintDocumentKind.PickupReceipt)
                    && (j.Status == nameof(PrintJobStatus.Succeeded) || j.Status == nameof(PrintJobStatus.Sending)))
                .Select(j => j.OrderId).Distinct().ToListAsync(ct)).ToHashSet();
        var driverIds = deliveries.Where(d => d.DriverId != null).Select(d => d.DriverId!).Distinct().ToList();
        var drivers = await _db.Drivers.AsNoTracking().Where(d => driverIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, d => d.Name, ct);

        var queue = new List<QueueOrderDto>();
        var ordersById = deliveryOrders.ToDictionary(o => o.Id);
        var deliveryOrderIdList = deliveryOrders.Select(o => o.Id).ToList();
        var amended = deliveryOrderIdList.Count == 0 ? new HashSet<string>()
            : (await _db.DeliveryEvents.AsNoTracking().Where(e => deliveryOrderIdList.Contains(e.OrderId) && e.Type == AmendDeliveryOrderHandler.EventType)
                .Select(e => e.OrderId).Distinct().ToListAsync(ct)).ToHashSet();
        foreach (var delivery in deliveries)
        {
            if (!ordersById.TryGetValue(delivery.OrderId, out var order)) continue;   // cancelled before it left: leftover row
            queue.Add(ForDelivery(order, delivery, printed.Contains(order.Id),
                delivery.DriverId is { } id ? drivers.GetValueOrDefault(id) ?? delivery.DriverNameAtHandover : null)
                with { IsAmended = amended.Contains(order.Id) });
        }
        var pickupIds = pickups.Select(o => o.Id).ToList();
        var amendedPickups = pickupIds.Count == 0 ? new HashSet<string>()
            : (await _db.AuditEvents.AsNoTracking().Where(a => pickupIds.Contains(a.ReferenceId!)
                    && a.Id.StartsWith("audit-amend-"))
                .Select(a => a.ReferenceId!).Distinct().ToListAsync(ct)).ToHashSet();
        foreach (var pickup in pickups)
            queue.Add(ForPickup(pickup, printed.Contains(pickup.Id)) with { IsAmended = amendedPickups.Contains(pickup.Id) });

        return queue.OrderBy(q => q.CreatedAtUtc).ToList();
    }

    private static string PaymentStateOf(OrderEntity order) =>
        order.AwaitingCollection ? "pay_at_counter"
        : order.ElectronicPaymentStatus == "pending" ? "pending_transfer"
        : order.OrderType == "delivery" && order.PaymentMethod == "cash" && !order.IsPaid && order.TotalPiastres > 0 ? "cash_on_delivery"
        : "paid";

    internal static QueueOrderDto ForDelivery(OrderEntity order, DeliveryEntity delivery, bool kitchenPrinted, string? driverName)
    {
        var status = Enum.Parse<DeliveryStatus>(delivery.Status);
        var voided = order.Status == "cancelled";
        var payment = voided ? "nothing_to_collect" : PaymentStateOf(order);
        var pending = payment == "pending_transfer";
        var atRestaurant = status is DeliveryStatus.New or DeliveryStatus.Preparing or DeliveryStatus.Ready;
        // The kitchen paper not reaching the printer is a warning with its own button, never a gate: a printer that is
        // off must not stop the restaurant from preparing, dispatching or handing over (owner review, 2026-11-24).
        var (stage, label, action, actionLabel) = status switch
        {
            DeliveryStatus.New or DeliveryStatus.Preparing when !kitchenPrinted =>
                ("new", "جديد", "mark_ready", "جاهز للتسليم"),
            DeliveryStatus.New or DeliveryStatus.Preparing => ("preparing", "قيد التحضير", "mark_ready", "جاهز للتسليم"),
            DeliveryStatus.Ready when pending => ("ready", "جاهز - مستني تأكيد التحويل", "confirm_transfer", "أكّد التحويل"),
            DeliveryStatus.Ready => ("ready", "جاهز للتسليم", "assign", "سلّم للسائق"),
            DeliveryStatus.Assigned or DeliveryStatus.HandedToDriver or DeliveryStatus.OutForDelivery =>
                ("out", "مع السائق", "record_result", "سجّل نتيجة التوصيل"),
            // Owner, 2026-11-25: the queue has no settlement step - a driver is settled from his name (his account).
            DeliveryStatus.Delivered => ("delivered", "اتسلّم للعميل", (string?)null, (string?)null),
            DeliveryStatus.Failed => ("failed", "فشل التوصيل", null, null),
            DeliveryStatus.Returned => ("returned", "رجع للمطعم", null, null),
            _ => ("out", delivery.Status, (string?)null, (string?)null),
        };
        if (voided && stage is "failed" or "returned") label += " - مستني تسوية السائق";
        // A paid order that never reached its customer still holds their money: it is refunded by hand (owner, 2026-11-24).
        var needsRefund = status is DeliveryStatus.Failed or DeliveryStatus.Returned && payment == "paid"
            && order.RefundAmountPiastres < order.TotalPiastres;
        var printMissing = atRestaurant && !kitchenPrinted;
        var attention = needsRefund ? "مدفوع وما وصلش للعميل - محتاج مرتجع"
            : pending ? "التحويل لسه ما اتأكدش - ما يخرجش مع السائق قبل التأكيد"
            : printMissing ? "ورقة المطبخ ما وصلتش للطابعة" : null;
        var collect = payment == "cash_on_delivery" ? order.TotalPiastres - order.RefundAmountPiastres : 0;
        return new QueueOrderDto(order.Id, order.OrderNumber, "delivery", order.CustomerName, order.CustomerPhone,
            order.DeliveryArea, order.DeliveryAddress, order.TotalPiastres, order.PaymentMethod, payment,
            stage, label, action, actionLabel,
            CanCancel: atRestaurant && payment is ("cash_on_delivery" or "pending_transfer"),
            CancelNeedsAdmin: kitchenPrinted, KitchenPrinted: kitchenPrinted,
            delivery.Id, delivery.Status, delivery.DriverId, driverName, collect, needsRefund, attention,
            order.CreatedAtUtc, order.RequestedPickupAtUtc, null, order.ElectronicPaymentStatus, order.AwaitingCollection,
            printMissing ? "print_kitchen" : null, printMissing ? "اطبع ورقة المطبخ" : null,
            // The same conditions AmendDeliveryOrderHandler checks; the server decides again when it is pressed.
            CanEdit: atRestaurant && payment == "cash_on_delivery" && order.CompAmountPiastres == 0 && order.RefundAmountPiastres == 0,
            DeliveryServiceName: order.DeliveryServiceName);
    }

    internal static QueueOrderDto ForPickup(OrderEntity order, bool kitchenPrinted)
    {
        var payment = PaymentStateOf(order);
        string stage, label; string? action, actionLabel;
        var open = order.HandedOverAtUtc is null;
        var stageKey = !open ? "completed" : kitchenPrinted ? "preparing" : "new";
        var stageName = stageKey switch { "completed" => $"اتسلّم للعميل ({order.HandedOverBy})", "new" => "جديد", _ => "قيد التحضير" };
        // Handing over never waits for the printer (owner review, 2026-11-24): a missing kitchen paper is a warning.
        if (!open) (stage, label, action, actionLabel) = (stageKey, stageName, null, null);
        else if (order.AwaitingCollection) (stage, label, action, actionLabel) = (stageKey, stageName + " - يدفع وهو بيستلم", "collect", "العميل وصل: حصّل وسلّم");
        else (stage, label, action, actionLabel) = (stageKey, stageName + " - مدفوع", "hand_over", "العميل وصل: سلّم واطبع الإيصال");
        var printMissing = open && !kitchenPrinted;
        var attention = payment == "pending_transfer" ? "التحويل لسه ما اتأكدش"
            : printMissing ? "ورقة المطبخ ما وصلتش للطابعة" : null;
        return new QueueOrderDto(order.Id, order.OrderNumber, "pickup", order.CustomerName, order.CustomerPhone, null, null,
            order.TotalPiastres, order.PaymentMethod, payment, stage, label, action, actionLabel,
            CanCancel: open && payment is ("pay_at_counter" or "pending_transfer"),
            CancelNeedsAdmin: kitchenPrinted, KitchenPrinted: kitchenPrinted,
            null, null, null, null, 0, false, attention,
            order.CreatedAtUtc, order.RequestedPickupAtUtc, order.HandedOverAtUtc, order.ElectronicPaymentStatus, order.AwaitingCollection,
            printMissing ? "print_kitchen" : null, printMissing ? "اطبع ورقة المطبخ" : null,
            CanEdit: open && order.Status != "cancelled" && (payment == "pay_at_counter" || order.IsPaid)
                && order.ElectronicPaymentStatus != "pending" && order.CompAmountPiastres == 0 && order.RefundAmountPiastres == 0);
    }
}
