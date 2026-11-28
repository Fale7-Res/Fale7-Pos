namespace Falah.Infrastructure.Orders;

using System.Data;
using System.Text.Json;
using Falah.Application.Orders;
using Falah.Domain.Audit;
using Falah.Domain.Authorization;
using Falah.Domain.Common;
using Falah.Domain.Delivery;
using Falah.Domain.Financial;
using Falah.Domain.Inventory;
using Falah.Domain.Orders;
using Falah.Domain.Pricing;
using Falah.Infrastructure.BusinessDay;
using Falah.Infrastructure.Persistence;
using Falah.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Owner, restaurant trial 2026-11-27: «أوردرات الدليفري لو أوردر أخدته عايز أعدّل أضيف أو أشيل منه أي حاجة قبل ما
/// يتمضى على السواق» - and it keeps its number, marked «معدّل».
///
/// Only a cash-on-delivery order nothing has been collected for (so no money moves), still New/Preparing/Ready (not
/// with a driver), with no refund or comp, inside the business day it was sold in. Its items are replaced by the new
/// list, priced now like a checkout (a kept line keeps its offer or gift, re-checked like a sale's); the delivery fee,
/// the discount (within the manager's limit) and the tax snapshot it was sold with stay. The
/// ingredients of the old lines go back to stock and the new lines' are taken (the delivery bag is not touched). A
/// delivery event "amended" marks it, and the audit trail keeps the lines before and after - the amendment ticket
/// (OrderAutoPrintService.TryPrintAmendmentAsync) is composed from them.
///
/// Who: «delivery_edit», or a manager's approval issued for "delivery_edit". RequestId replays through the event.
/// </summary>
public sealed class AmendDeliveryOrderHandler
{
    public const string Permission = "delivery_edit";
    public const string EventType = "amended";

    private readonly FalahDbContext _db;
    private readonly IApprovalRegistry _approvalRegistry;
    private readonly MenuPricingService _pricing;
    private readonly InventoryDeductionService _inventory;
    private readonly IAuditLog _auditLog;

    public AmendDeliveryOrderHandler(FalahDbContext db, IApprovalRegistry approvalRegistry, MenuPricingService pricing,
        InventoryDeductionService inventory, IAuditLog auditLog)
    {
        _db = db; _approvalRegistry = approvalRegistry; _pricing = pricing; _inventory = inventory; _auditLog = auditLog;
    }

    public static string EventId(string requestId) => $"delivery-amend-{requestId}";
    public static string AuditId(string requestId) => $"audit-amend-{requestId}";

    public async Task<AmendDeliveryOrderResult> HandleAsync(AmendDeliveryOrderRequest request, CancellationToken ct = default)
    {
        InputRules.AssertRequestId(request.RequestId);
        if (await ReplayAsync(request.RequestId, request.OrderId, ct) is { } replay) return replay;
        if (request.Items is not { Count: > 0 }) throw new DomainException("الأوردر لازم يفضل فيه صنف واحد على الأقل. لو عايز تلغيه استخدم «إلغاء».");

        var actorUser = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == request.ActorUserId, ct)
            ?? throw new InvalidOperationException("المستخدم غير موجود.");
        var actor = OrderMapper.ToActor(actorUser);
        ManagerApproval? approval = null;
        if (!string.IsNullOrEmpty(request.ManagerApprovalId))
        {
            var approver = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == request.ManagerApproverUserId, ct)
                ?? throw new DomainException("المعتمد غير موجود.");
            approval = new ManagerApproval(request.ManagerApprovalId, approver.Id, approver.Name, approver.Role, DateTimeOffset.UtcNow, Permission, "تعديل أوردر دليفري");
        }

        var now = DateTimeOffset.UtcNow;
        // Review 2026-11-28: the lines it keeps come back with the offer or gift they were sold under (the edit dialog
        // sends each line's PriceRuleId), so they are priced as they were sold - an offer still has to be live.
        var resolved = await _pricing.ResolveAsync(request.Items, now, OrderType.Delivery, PricingRules.StationOf(request.CustomerPrintRoute), ct);
        var items = resolved.Select(r => r.Item).ToList();

        await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await FinancialAdmission.AcquireAsync(_db, ct);
        if (await ReplayAsync(request.RequestId, request.OrderId, ct) is { } admissionReplay) return admissionReplay;

        var orderEntity = await _db.Orders
            .FromSqlRaw("SELECT * FROM Orders WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE Id = {0}", request.OrderId)
            .Include(o => o.Items).Include(o => o.Refunds).FirstOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("الطلب غير موجود.");
        var delivery = await _db.Deliveries
            .FromSqlRaw("SELECT * FROM Deliveries WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE OrderId = {0}", request.OrderId)
            .FirstOrDefaultAsync(ct)
            ?? throw new DomainException("هذا الطلب ليس طلب توصيل.");

        var order = OrderMapper.ToDomain(orderEntity);
        if (order.Status == OrderStatus.Cancelled) throw new DomainException("الطلب ملغى.");
        if (!CheckoutRules.IsCashOnDelivery(order.OrderType, order.PaymentMethod, order.Total) || order.IsPaid || orderEntity.Refunds.Count > 0)
            throw new DomainException("التعديل متاح لأوردر دفع عند الاستلام لسه ما اتحصّلش. الأوردر المدفوع يتلغى ويتسجل تاني.");
        if (orderEntity.CompAmountPiastres > 0)
            throw new DomainException("الأوردر عليه ضيافة، فما ينفعش يتعدل. الغيه وسجّله تاني.");
        var deliveryStatus = Enum.Parse<DeliveryStatus>(delivery.Status);
        if (deliveryStatus is not (DeliveryStatus.New or DeliveryStatus.Preparing or DeliveryStatus.Ready))
            throw new DomainException("الأوردر اتسلّم للطيار، فما ينفعش يتعدل.");
        var openDayId = await BusinessDayGate.RequireOpenAsync(_db, ct);
        if (orderEntity.BusinessDayId is not null && orderEntity.BusinessDayId != openDayId)
            throw new DomainException("الأوردر من يوم شغل مقفول، فما ينفعش يتعدل.");

        var discount = Money.FromPiastres(orderEntity.DiscountPiastres);
        var newItemsValue = CheckoutRules.ComputeSubtotal(items);
        if (discount > newItemsValue)
            throw new DomainException("الخصم اللي على الأوردر أكبر من قيمة الأصناف الجديدة. الغيه وسجّله تاني.");
        // Review 2026-11-28: the discount stays in pounds, so taking items off raises its share. Past the Settings limit
        // (10% unless changed) that is a discount a manager has to give - the same rule as at the till.
        if (discount.IsPositive && newItemsValue < CheckoutRules.ComputeSubtotal(order.Items))
        {
            var limit = await _db.Settings.AsNoTracking().Where(s => s.Id == SettingsEntity.SingletonId)
                .Select(s => s.MaxDiscountWithoutApprovalBasisPoints).FirstOrDefaultAsync(ct) ?? PricingRules.DefaultMaxDiscountWithoutApprovalBasisPoints;
            if (PricingRules.DiscountNeedsApproval(discount, newItemsValue, limit) && !AuthorizationPolicy.CanIssueApproval(actor, "orders_discount"))
                throw new DomainException($"بعد التعديل الخصم ({discount.Egp} ج) بقى أكتر من {limit / 100m:0.##}% من الأصناف، وده محتاج مدير. "
                    + "خلّي مدير يعمل التعديل، أو الغي الأوردر وسجّله تاني.");
        }

        TaxRule? taxRule = orderEntity.TaxRateBasisPoints is { } rate && Enum.TryParse<TaxMode>(orderEntity.TaxMode, true, out var mode)
            ? new TaxRule("frozen", orderEntity.TaxRuleName ?? "", rate, mode, true) : null;
        var plan = CheckoutRules.BuildPlan(OrderType.Delivery, order.PaymentMethod, items, discount, taxRule,
            Money.FromPiastres(orderEntity.DeliveryFeePiastres), Money.Zero, Money.Zero, null, null, false);
        // Review 2026-11-28: a gift the order keeps has to be earned by its new total; an offer's daily / overall limit
        // counts only what the edit adds (the order's own pieces are already in the figures).
        OrderOffers.AssertGiftsEarned(resolved, plan.PayableTotal, plan.DeliveryFee);
        await OrderOffers.AssertLimitsAsync(_db, resolved, now, ct, PiecesAlreadyCounted(orderEntity, now));

        // Checked last, so a refused edit never spends the approval.
        var authorization = AuthorizationPolicy.AuthorizeCommand(_approvalRegistry, actor, Permission, approval, requireApproval: true);
        var amended = OrderMapper.ToEntity(Order.Create(plan, orderEntity.Id, orderEntity.OrderNumber, orderEntity.SequenceNumber,
            orderEntity.CashierId, orderEntity.ShiftId, items, orderEntity.CheckoutRequestId, orderEntity.BusinessDayId ?? openDayId,
            orderEntity.CreatedAtUtc, orderEntity.CustomerName, orderEntity.CustomerPhone, orderEntity.DeliveryAddress,
            orderEntity.DeliveryArea, discount, null, null, null, orderEntity.TaxRateBasisPoints, orderEntity.TaxMode, orderEntity.TaxRuleName));

        var before = orderEntity.Items.Select(ToLine).ToList();
        var after = amended.Items.Select(ToLine).ToList();

        _db.RemoveRange(orderEntity.Items);
        orderEntity.Items = amended.Items.Select(i => { i.Id = 0; i.OrderId = orderEntity.Id; return i; }).ToList();
        orderEntity.SubtotalPiastres = amended.SubtotalPiastres;
        orderEntity.TaxableBasePiastres = amended.TaxableBasePiastres;
        orderEntity.TaxAmountPiastres = amended.TaxAmountPiastres;
        orderEntity.TotalPiastres = amended.TotalPiastres;
        orderEntity.Version++;

        // Stock: every ingredient the order's lines took goes back, then the new lines take theirs.
        await ReverseLineUsageAsync(orderEntity.Id, actorUser.Name, now, ct);
        await _inventory.DeductForOrderAsync(orderEntity.Id, orderEntity.OrderType, resolved, actorUser.Name, now, ct, includePackaging: false);

        _db.DeliveryEvents.Add(new DeliveryEventEntity
        {
            Id = EventId(request.RequestId), DeliveryId = delivery.Id, OrderId = delivery.OrderId, DriverId = delivery.DriverId, TripId = delivery.TripId,
            Type = EventType, Reason = "تعديل الأوردر", Actor = actorUser.Name, Approver = authorization.Approver?.ApproverName, CreatedAtUtc = now,
        });
        _auditLog.Append(new AuditEvent(
            AuditId(request.RequestId), actorUser.Id, actorUser.Name, actorUser.Role,
            $"تعديل أوردر دليفري {orderEntity.OrderNumber}", "order",
            $"الحساب: {amended.TotalPiastres} قرش بدل {order.Total.Piastres} قرش - "
                + string.Join("، ", OrderAmendment.Diff(before, after).Select(c => $"{(c.QuantityDelta > 0 ? "زيادة" : "إلغاء")} {Math.Abs(c.QuantityDelta)} {c.ProductName}")),
            "warning", now, ShiftId: orderEntity.ShiftId, AuthorizedBy: authorization.Approver?.ApproverName,
            PreviousValue: JsonSerializer.Serialize(before), NewValue: JsonSerializer.Serialize(after),
            OperationId: request.RequestId, ReferenceId: orderEntity.Id));

        await _db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new AmendDeliveryOrderResult(orderEntity.Id, orderEntity.OrderNumber, orderEntity.TotalPiastres, WasReplayed: false);
    }

    /// <summary>The lines before and after an amendment, as its ticket prints them.</summary>
    public static (IReadOnlyList<AmendmentLine> Before, IReadOnlyList<AmendmentLine> After)? ReadLines(AuditEventEntity? audit)
    {
        if (audit?.PreviousValue is not { } was || audit.NewValue is not { } now) return null;
        return (JsonSerializer.Deserialize<List<AmendmentLine>>(was) ?? new(), JsonSerializer.Deserialize<List<AmendmentLine>>(now) ?? new());
    }

    private static AmendmentLine ToLine(OrderItemEntity i) => new(i.ProductName, i.VariantName, i.Notes, i.Quantity, i.PreparationStation);

    /// <summary>Gives back every recipe usage the order's lines posted and nothing has reversed yet - the packaging
    /// movement is the order's, not a line's, and stays.</summary>
    private async Task ReverseLineUsageAsync(string orderId, string createdBy, DateTimeOffset now, CancellationToken ct)
    {
        await Falah.Infrastructure.Inventory.InventoryWriteLock.AcquireAsync(_db, ct);
        var prefix = $"usage-{orderId}-";
        var usages = await _db.StockMovements.AsNoTracking()
            .Where(m => m.ReferenceType == "order" && m.ReferenceId == orderId && m.Type == nameof(StockMovementType.Usage)
                && m.Direction == nameof(StockDirection.Out) && m.IdempotencyKey.StartsWith(prefix))
            .ToListAsync(ct);
        if (usages.Count == 0) return;
        var keys = usages.Select(u => $"usage-reversal-{u.IdempotencyKey}").ToList();
        var reversed = (await _db.StockMovements.AsNoTracking().Where(m => keys.Contains(m.IdempotencyKey)).Select(m => m.IdempotencyKey).ToListAsync(ct)).ToHashSet();
        var operationId = $"op-{Guid.NewGuid():N}";
        foreach (var usage in usages.Where(u => !reversed.Contains($"usage-reversal-{u.IdempotencyKey}")))
        {
            _db.StockMovements.Add(new StockMovementEntity
            {
                IdempotencyKey = $"usage-reversal-{usage.IdempotencyKey}", InventoryItemId = usage.InventoryItemId,
                Type = nameof(StockMovementType.UsageReversal), Direction = nameof(StockDirection.In),
                QuantityMilliUnits = usage.QuantityMilliUnits, ReferenceType = "order", ReferenceId = orderId,
                Reason = "تعديل أوردر دليفري", CreatedBy = createdBy, OperationId = operationId, CreatedAtUtc = now,
            });
        }
    }

    /// <summary>What the order already holds of each offer, as OfferUsage counts it: today's figure only if the order
    /// was sold today (Cairo).</summary>
    private static Dictionary<string, Falah.Infrastructure.Pricing.OfferUsage.Sold> PiecesAlreadyCounted(OrderEntity order, DateTimeOffset nowUtc)
    {
        var (dayStart, dayEnd) = BusinessClock.UtcRangeForBusinessDate(BusinessClock.BusinessDate(nowUtc));
        var today = order.CreatedAtUtc >= dayStart && order.CreatedAtUtc < dayEnd;
        return order.Items.Where(i => i.PriceRuleId is not null).GroupBy(i => i.PriceRuleId!)
            .ToDictionary(g => g.Key, g => new Falah.Infrastructure.Pricing.OfferUsage.Sold(today ? g.Sum(i => i.Quantity) : 0, g.Sum(i => i.Quantity)));
    }

    private async Task<AmendDeliveryOrderResult?> ReplayAsync(string requestId, string orderId, CancellationToken ct)
    {
        var existing = await _db.DeliveryEvents.AsNoTracking().FirstOrDefaultAsync(e => e.Id == EventId(requestId), ct);
        if (existing is null) return null;
        // Review 2026-11-28: a request id that edited another order is not this order's edit.
        if (existing.OrderId != orderId) throw new DomainException("رقم العملية ده اتستخدم في تعديل أوردر تاني.");
        var order = await _db.Orders.AsNoTracking().Where(o => o.Id == existing.OrderId)
            .Select(o => new { o.Id, o.OrderNumber, o.TotalPiastres }).FirstAsync(ct);
        return new AmendDeliveryOrderResult(order.Id, order.OrderNumber, order.TotalPiastres, WasReplayed: true);
    }
}
