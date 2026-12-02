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
    public const string AddressOnlyReason = "تعديل العنوان فقط";
    public const string ServiceOnlyReason = "تعديل خدمة التوصيل فقط";
    public const string AddressAndServiceOnlyReason = "تعديل العنوان وخدمة التوصيل فقط";
    public const string ItemsAndServiceReason = "تعديل الأصناف وخدمة التوصيل";
    public const string ItemsAndAddressServiceReason = "تعديل الأصناف والعنوان وخدمة التوصيل";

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

        await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await FinancialAdmission.AcquireAsync(_db, ct);
        if (await ReplayAsync(request.RequestId, request.OrderId, ct) is { } admissionReplay) return admissionReplay;

        var orderEntity = await _db.Orders
            .FromSqlRaw("SELECT * FROM Orders WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE Id = {0}", request.OrderId)
            .Include(o => o.Items).Include(o => o.Refunds).FirstOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("الطلب غير موجود.");
        var isPickup = orderEntity.OrderType == "pickup";
        var delivery = isPickup ? null : await _db.Deliveries
            .FromSqlRaw("SELECT * FROM Deliveries WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE OrderId = {0}", request.OrderId)
            .FirstOrDefaultAsync(ct)
            ?? throw new DomainException("هذا الطلب ليس طلب توصيل.");

        var order = OrderMapper.ToDomain(orderEntity);
        var netPaidPiastres = Math.Max(0, orderEntity.AmountPaidPiastres - orderEntity.ChangeDuePiastres);
        if (order.Status == OrderStatus.Cancelled) throw new DomainException("الطلب ملغى.");
        if (isPickup)
        {
            if (orderEntity.HandedOverAtUtc is not null || orderEntity.AwaitingCollection is false && !order.IsPaid
                || order.ElectronicPayment?.Status == ElectronicPaymentStatus.Pending || orderEntity.Refunds.Count > 0
                || orderEntity.RefundAmountPiastres > 0)
                throw new DomainException("تعديل الاستلام متاح قبل تسليم الطلب فقط، وبعد تأكيد أي تحويل إلكتروني.");
            if (request.Address is not null || request.DeliveryServiceId is not null)
                throw new DomainException("طلب الاستلام لا يحتوي على عنوان أو خدمة توصيل.");
        }
        else if (!CheckoutRules.IsCashOnDelivery(order.OrderType, order.PaymentMethod, order.Total) || order.IsPaid || orderEntity.Refunds.Count > 0)
            throw new DomainException("التعديل متاح لطلب التوصيل النقدي قبل إسناده للسائق.");
        if (orderEntity.CompAmountPiastres > 0)
            throw new DomainException("الأوردر عليه ضيافة، فما ينفعش يتعدل. الغيه وسجّله تاني.");
        if (!isPickup)
        {
            var deliveryStatus = Enum.Parse<DeliveryStatus>(delivery!.Status);
            if (deliveryStatus is not (DeliveryStatus.New or DeliveryStatus.Preparing or DeliveryStatus.Ready))
                throw new DomainException("الأوردر اتسلّم للطيار، فما ينفعش يتعدل.");
            if (delivery.DriverId is not null)
                throw new DomainException("مينفعش تعديل العنوان أو خدمة التوصيل بعد إسناد الطلب لطيار.");
        }
        var openDayId = await BusinessDayGate.RequireOpenAsync(_db, ct);
        if (orderEntity.BusinessDayId is not null && orderEntity.BusinessDayId != openDayId)
            throw new DomainException("الأوردر من يوم شغل مقفول، فما ينفعش يتعدل.");

        var before = orderEntity.Items.Select(ToLine).ToList();
        var beforeAddress = AddressSummary(orderEntity);
        var beforeServiceName = orderEntity.DeliveryServiceName;
        var beforeDeliveryFeePiastres = orderEntity.DeliveryFeePiastres;
        var address = request.Address is null ? null : NormalizeAddress(request.Address);
        var addressChanged = address is not null && !AddressEquals(orderEntity, address);
        var serviceChanged = request.DeliveryServiceId is not null && request.DeliveryServiceId != orderEntity.DeliveryServiceId;
        var itemsChanged = !SameItems(request.Items, orderEntity.Items);
        if (!itemsChanged && !addressChanged && !serviceChanged) throw new DomainException("ما غيّرتش حاجة في الأوردر.");

        // Review 2026-12-02: "the customer has paid something" is the money fact, not IsPaid - after a first edit upwards the
        // order is no longer IsPaid (it awaits the balance) but still holds what was paid, and a second edit must respect it.
        var hasPrepayment = isPickup && netPaidPiastres > 0;
        var paidPickupBaseline = hasPrepayment
            ? await PaidPickupAccounting.LoadBaselineAsync(_db, orderEntity.Id, ct)
            : null;

        // Review 2026-12-02: a delivery is sold in the shift that took it. Once that shift is closed its items and fee are part
        // of a closed period (statement, reports), so only the address - no money - may still change.
        if (!isPickup && (itemsChanged || serviceChanged)
            && !await _db.Shifts.AsNoTracking().AnyAsync(s => s.Id == orderEntity.ShiftId && s.Status == nameof(Falah.Domain.Shifts.ShiftStatus.Open), ct))
            throw new DomainException("الأوردر ده من وردية اتقفلت، فتعديل الأصناف أو خدمة التوصيل هيغيّر حساب وردية مقفولة. "
                + "الغيه وسجّله تاني، أو عدّل العنوان بس.");

        DeliveryServiceEntity? selectedService = null;
        var deliveryFee = Money.FromPiastres(isPickup ? 0 : orderEntity.DeliveryFeePiastres);
        if (serviceChanged)
        {
            selectedService = await _db.DeliveryServices.AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == request.DeliveryServiceId, ct)
                ?? throw new DomainException("خدمة التوصيل المختارة مش موجودة. حدّث قائمة الخدمات وجرب تاني.");
            if (!selectedService.Active) throw new DomainException("خدمة التوصيل المختارة متوقفة. اختار خدمة تانية.");
            deliveryFee = Money.FromPiastres(selectedService.FeePiastres ?? 0);
            _ = DeliveryRules.ResolveDeliveryFee(OrderType.Delivery, deliveryFee,
                new DeliveryRules.DeliveryServiceTerms(selectedService.Active, deliveryFee));
        }

        // Editing only the address must not reprice the menu, reverse/re-deduct stock, or change the order total.
        // Item changes keep the existing server pricing, discount, tax and stock workflow.
        List<MenuPricingService.ResolvedItem>? resolved = null;
        OrderEntity? amendedEntity = null;
        var after = before;
        if (itemsChanged)
        {
            var orderType = isPickup ? OrderType.Pickup : OrderType.Delivery;
            resolved = await _pricing.ResolveAsync(request.Items, now, orderType, PricingRules.StationOf(request.CustomerPrintRoute), ct);
            var items = resolved.Select(r => r.Item).ToList();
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
            var plan = CheckoutRules.BuildPlan(orderType, order.PaymentMethod, items, discount, taxRule,
                deliveryFee, Money.Zero, Money.Zero, order.SplitPayments, null, isPickup);
            if (hasPrepayment && plan.PayableTotal.Piastres < netPaidPiastres)
                throw new DomainException("لا يمكن تخفيض إجمالي طلب الاستلام بعد دفعه. يمكن إضافة أصناف وزيادة المبلغ المستحق عند الاستلام فقط.");
            // Review 2026-11-28: a gift the order keeps has to be earned by its new total; an offer's daily / overall limit
            // counts only what the edit adds (the order's own pieces are already in the figures).
            OrderOffers.AssertGiftsEarned(resolved, plan.PayableTotal, plan.DeliveryFee);
            await OrderOffers.AssertLimitsAsync(_db, resolved, now, ct, PiecesAlreadyCounted(orderEntity, now));

            // Checked last, so a refused edit never spends the approval.
            amendedEntity = OrderMapper.ToEntity(Order.Create(plan, orderEntity.Id, orderEntity.OrderNumber, orderEntity.SequenceNumber,
                orderEntity.CashierId, orderEntity.ShiftId, items, orderEntity.CheckoutRequestId, orderEntity.BusinessDayId ?? openDayId,
                orderEntity.CreatedAtUtc, orderEntity.CustomerName, orderEntity.CustomerPhone, isPickup ? null : orderEntity.DeliveryAddress,
                orderEntity.DeliveryArea, discount, null, null, null, orderEntity.TaxRateBasisPoints, orderEntity.TaxMode, orderEntity.TaxRuleName));
            after = amendedEntity.Items.Select(ToLine).ToList();
        }

        // Checked after validation, before the address or order is mutated.
        var authorization = AuthorizationPolicy.AuthorizeCommand(_approvalRegistry, actor, Permission, approval, requireApproval: true);
        if (hasPrepayment && itemsChanged && paidPickupBaseline is null)
        {
            _auditLog.Append(new AuditEvent(
                PaidPickupAccounting.BaseId(orderEntity.Id), actorUser.Id, actorUser.Name, actorUser.Role,
                $"تثبيت أساس بيع أوردر استلام {orderEntity.OrderNumber}", "order",
                "قيم البيع الأصلية قبل أول تعديل على أوردر استلام مدفوع؛ تستخدم لفصل الزيادة على وردية تحصيلها.",
                "normal", now, ShiftId: orderEntity.ShiftId,
                PreviousValue: JsonSerializer.Serialize(PaidPickupAccounting.FromOrder(orderEntity)),
                ReferenceId: orderEntity.Id));
        }
        if (itemsChanged)
        {
            _db.RemoveRange(orderEntity.Items);
            orderEntity.Items = amendedEntity!.Items.Select(i => { i.Id = 0; i.OrderId = orderEntity.Id; return i; }).ToList();
            orderEntity.SubtotalPiastres = amendedEntity.SubtotalPiastres;
            orderEntity.TaxableBasePiastres = amendedEntity.TaxableBasePiastres;
            orderEntity.TaxAmountPiastres = amendedEntity.TaxAmountPiastres;
            orderEntity.TotalPiastres = amendedEntity.TotalPiastres;
            orderEntity.DeliveryFeePiastres = deliveryFee.Piastres;
            if (hasPrepayment)
            {
                var outstanding = Math.Max(0, orderEntity.TotalPiastres - netPaidPiastres);
                orderEntity.AwaitingCollection = outstanding > 0;
                orderEntity.IsPaid = outstanding == 0;
            }

            // Stock: every ingredient the order's lines took goes back, then the new lines take theirs.
            await ReverseLineUsageAsync(orderEntity.Id, actorUser.Name, now, ct);
            await _inventory.DeductForOrderAsync(orderEntity.Id, orderEntity.OrderType, resolved!, actorUser.Name, now, ct, includePackaging: false);
        }
        else if (serviceChanged)
        {
            orderEntity.TotalPiastres = checked(orderEntity.TotalPiastres - orderEntity.DeliveryFeePiastres + deliveryFee.Piastres);
            orderEntity.DeliveryFeePiastres = deliveryFee.Piastres;
        }
        if (serviceChanged)
        {
            orderEntity.DeliveryServiceId = selectedService!.Id;
            orderEntity.DeliveryServiceName = selectedService.Name;
        }
        if (addressChanged)
        {
            orderEntity.DeliveryArea = address!.Area;
            orderEntity.DeliveryStreet = address.Street;
            orderEntity.DeliveryBuilding = address.Building;
            orderEntity.DeliveryFloor = address.Floor;
            orderEntity.DeliveryApartment = address.Apartment;
            orderEntity.DeliveryLandmark = address.Landmark;
            orderEntity.DeliveryNotes = address.Notes;
            orderEntity.DeliveryAddress = Falah.Domain.Delivery.DeliveryRules.ComposeDeliveryAddress(
                address.Area, address.Street, address.Building, address.Floor, address.Apartment, address.Landmark);
        }
        orderEntity.Version++;

        if (delivery is not null)
        {
            _db.DeliveryEvents.Add(new DeliveryEventEntity
            {
                Id = EventId(request.RequestId), DeliveryId = delivery.Id, OrderId = delivery.OrderId, DriverId = delivery.DriverId, TripId = delivery.TripId,
                Type = EventType, Reason = AmendmentReason(itemsChanged, addressChanged, serviceChanged),
                Actor = actorUser.Name, Approver = authorization.Approver?.ApproverName, CreatedAtUtc = now,
            });
        }
        var detailParts = new List<string>();
        if (itemsChanged)
            detailParts.Add($"الحساب: {orderEntity.TotalPiastres} قرش بدل {order.Total.Piastres} قرش - "
                + string.Join("، ", OrderAmendment.Diff(before, after).Select(c => $"{(c.QuantityDelta > 0 ? "زيادة" : "إلغاء")} {Math.Abs(c.QuantityDelta)} {c.ProductName}")));
        if (addressChanged)
            detailParts.Add($"العنوان: [{beforeAddress}] ← [{AddressSummary(orderEntity)}]");
        if (serviceChanged)
            detailParts.Add($"خدمة التوصيل: [{beforeServiceName ?? "بدون خدمة"} / {beforeDeliveryFeePiastres / 100m:0.##} ج] ← [{selectedService!.Name} / {deliveryFee.Egp:0.##} ج]");
        _auditLog.Append(new AuditEvent(
            AuditId(request.RequestId), actorUser.Id, actorUser.Name, actorUser.Role,
            $"تعديل {(isPickup ? "طلب استلام" : "أوردر دليفري")} {orderEntity.OrderNumber}", "order",
            string.Join(" | ", detailParts),
            "warning", now, ShiftId: orderEntity.ShiftId, AuthorizedBy: authorization.Approver?.ApproverName,
            PreviousValue: JsonSerializer.Serialize(before), NewValue: JsonSerializer.Serialize(after),
            OperationId: request.RequestId, ReferenceId: orderEntity.Id));

        await _db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new AmendDeliveryOrderResult(orderEntity.Id, orderEntity.OrderNumber, orderEntity.TotalPiastres, WasReplayed: false,
            PrintJobsQueued: itemsChanged, AddressOnly: !itemsChanged && addressChanged && !serviceChanged,
            DeliveryServiceChanged: serviceChanged);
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
        var audit = existing is null
            ? await _db.AuditEvents.AsNoTracking().FirstOrDefaultAsync(e => e.Id == AuditId(requestId), ct)
            : null;
        if (existing is null && audit is null) return null;
        // Review 2026-11-28: a request id that edited another order is not this order's edit.
        var replayOrderId = existing?.OrderId ?? audit!.ReferenceId;
        if (replayOrderId != orderId) throw new DomainException("رقم العملية ده اتستخدم في تعديل أوردر تاني.");
        var order = await _db.Orders.AsNoTracking().Where(o => o.Id == replayOrderId)
            .Select(o => new { o.Id, o.OrderNumber, o.TotalPiastres }).FirstAsync(ct);
        var reason = existing?.Reason;
        var addressOnly = reason == AddressOnlyReason;
        var serviceChanged = reason is ServiceOnlyReason or AddressAndServiceOnlyReason
            or ItemsAndServiceReason or ItemsAndAddressServiceReason;
        var noItemPrint = reason is AddressOnlyReason or ServiceOnlyReason or AddressAndServiceOnlyReason;
        return new AmendDeliveryOrderResult(order.Id, order.OrderNumber, order.TotalPiastres, WasReplayed: true,
            PrintJobsQueued: !noItemPrint, AddressOnly: addressOnly, DeliveryServiceChanged: serviceChanged);
    }

    private static string AmendmentReason(bool itemsChanged, bool addressChanged, bool serviceChanged) =>
        (itemsChanged, addressChanged, serviceChanged) switch
        {
            (false, true, false) => AddressOnlyReason,
            (false, false, true) => ServiceOnlyReason,
            (false, true, true) => AddressAndServiceOnlyReason,
            (true, _, true) when addressChanged => ItemsAndAddressServiceReason,
            (true, _, true) => ItemsAndServiceReason,
            (true, true, false) => "تعديل الأصناف والعنوان",
            _ => "تعديل الأوردر",
        };

    private static DeliveryOrderAddressUpdate NormalizeAddress(DeliveryOrderAddressUpdate address)
    {
        static string? Part(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        var normalized = new DeliveryOrderAddressUpdate(Part(address.Area), Part(address.Street), Part(address.Building),
            Part(address.Floor), Part(address.Apartment), Part(address.Landmark), Part(address.Notes));
        if (normalized.Area is null) throw new DomainException("المنطقة مطلوبة في عنوان التوصيل.");
        if (normalized.Street is null) throw new DomainException("الشارع مطلوب في عنوان التوصيل.");
        if (normalized.Area.Length > 160 || normalized.Street.Length > 160 || normalized.Building?.Length > 120
            || normalized.Floor?.Length > 40 || normalized.Apartment?.Length > 40 || normalized.Landmark?.Length > 160
            || normalized.Notes?.Length > 500)
            throw new DomainException("أحد أجزاء العنوان أطول من الحد المسموح.");
        return normalized;
    }

    private static bool AddressEquals(OrderEntity order, DeliveryOrderAddressUpdate address) =>
        string.Equals(order.DeliveryArea, address.Area, StringComparison.Ordinal)
        && string.Equals(order.DeliveryStreet, address.Street, StringComparison.Ordinal)
        && string.Equals(order.DeliveryBuilding, address.Building, StringComparison.Ordinal)
        && string.Equals(order.DeliveryFloor, address.Floor, StringComparison.Ordinal)
        && string.Equals(order.DeliveryApartment, address.Apartment, StringComparison.Ordinal)
        && string.Equals(order.DeliveryLandmark, address.Landmark, StringComparison.Ordinal)
        && string.Equals(order.DeliveryNotes, address.Notes, StringComparison.Ordinal);

    private static bool SameItems(IReadOnlyList<CheckoutItemRequest> requested, IReadOnlyList<OrderItemEntity> current)
    {
        static string Key(string productId, string? variantId, int quantity, string? priceRuleId, string? notes) =>
            JsonSerializer.Serialize(new { productId, variantId, quantity, priceRuleId, notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim() });
        var requestedKeys = requested.Select(i => Key(i.ProductId, i.VariantId, i.Quantity, i.RequestedPriceRuleId, i.Notes))
            .OrderBy(k => k, StringComparer.Ordinal).ToList();
        var currentKeys = current.Select(i => Key(i.ProductId ?? "", i.VariantId, i.Quantity, i.PriceRuleId, i.Notes))
            .OrderBy(k => k, StringComparer.Ordinal).ToList();
        return requestedKeys.SequenceEqual(currentKeys, StringComparer.Ordinal);
    }

    private static string AddressSummary(OrderEntity order) =>
        Falah.Domain.Delivery.DeliveryRules.ComposeDeliveryAddress(order.DeliveryArea, order.DeliveryStreet,
            order.DeliveryBuilding, order.DeliveryFloor, order.DeliveryApartment, order.DeliveryLandmark)
        + (string.IsNullOrWhiteSpace(order.DeliveryNotes) ? "" : $" | ملاحظات: {order.DeliveryNotes.Trim()}");
}
