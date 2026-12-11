namespace Falah.Infrastructure.Orders;

using System.Text.Json;
using Falah.Application.Orders;
using Falah.Domain.Audit;
using Falah.Domain.Authorization;
using Falah.Domain.Common;
using Falah.Domain.Financial;
using Falah.Domain.Orders;
using Falah.Domain.Shifts;
using Falah.Infrastructure.Persistence;
using Falah.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// UI-0025 (owner decision 2026-11-22): the customer collects a pickup that was registered unpaid and
/// pays for it now, by any method. This is the moment it becomes a sale: the order's sale instant and
/// shift move to now and to the shift taking the money (the registration is kept in RegisteredAtUtc /
/// RegisteredShiftId), and the money posts exactly as a checkout's would - cash and card now, a transfer
/// as a claim awaiting confirmation. Until then the order was in no sales figure, so nothing already
/// reported moves. Replays by RequestId before anything is validated.
/// </summary>
public sealed class CollectPickupPaymentHandler
{
    private readonly FalahDbContext _db;
    private readonly IAuditLog _auditLog;

    public CollectPickupPaymentHandler(FalahDbContext db, IAuditLog auditLog)
    {
        _db = db;
        _auditLog = auditLog;
    }

    public async Task<CheckoutOrderResult> HandleAsync(CollectPickupPaymentRequest request, CancellationToken ct = default)
    {
        InputRules.AssertRequestId(request.RequestId);   // QA-03 (audit 2026-11-23): before the replay lookup
        if (await FindPaidByAsync(request.RequestId, ct) is { } replay) return ToResult(replay, wasReplayed: true);
        var cashierUser = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == request.CashierId, ct)
            ?? throw new InvalidOperationException("الكاشير غير موجود.");
        if (!AuthorizationPolicy.HasPermission(OrderMapper.ToActor(cashierUser), "pos"))
            throw new DomainException("ليس لديك صلاحية تحصيل طلب.");

        var paymentMethod = OrderEnumMapping.ParsePaymentMethod(request.PaymentMethod);
        var splits = request.SplitPayments?
            .Select(s => new PaymentSplit(OrderEnumMapping.ParsePaymentMethod(s.Method), Money.FromPiastres(s.AmountPiastres)))
            .ToList();

        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        try
        {
            await Falah.Infrastructure.BusinessDay.FinancialAdmission.AcquireAsync(_db, ct);
            if (await FindPaidByAsync(request.RequestId, ct) is { } admissionReplay) return ToResult(admissionReplay, wasReplayed: true);
            var businessDayId = await Falah.Infrastructure.BusinessDay.BusinessDayGate.RequireOpenAsync(_db, ct);
            var shift = await _db.Shifts.AsNoTracking().FirstOrDefaultAsync(s => s.Id == request.ShiftId, ct);
            if (shift?.Status != nameof(ShiftStatus.Open))
                throw new ShiftNotOpenException("يجب فتح وردية قبل تحصيل أي طلب.");

            var order = await _db.Orders
                .FromSqlRaw("SELECT * FROM Orders WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE Id = {0}", request.OrderId)
                .Include(o => o.Items)
                .FirstOrDefaultAsync(ct)
                ?? throw new DomainException("الطلب غير موجود.");
            if (order.Status == OrderStatus.Cancelled.ToWireString()) throw new DomainException("الطلب ده اتلغى.");
            if (!order.AwaitingCollection) throw new DomainException("الطلب ده مش مستني دفع عند الاستلام - غالبًا اتدفع قبل كده.");

            var previouslyPaid = Math.Max(0, order.AmountPaidPiastres - order.ChangeDuePiastres);
            var paidPickupBaseline = previouslyPaid > 0
                ? await PaidPickupAccounting.LoadBaselineAsync(_db, order.Id, ct)
                : null;
            var balanceDuePiastres = Math.Max(0, order.TotalPiastres - previouslyPaid);
            if (balanceDuePiastres <= 0) throw new DomainException("الأوردر مدفوع بالكامل بالفعل.");
            var balanceDue = Money.FromPiastres(balanceDuePiastres);
            var plan = CheckoutRules.BuildCollectionPlan(balanceDue, paymentMethod, Money.FromPiastres(request.AmountPaidPiastres), splits, request.WalletProvider);
            if (previouslyPaid > 0 && order.ElectronicPaymentMethod is not null && plan.ElectronicLeg is not null)
                throw new DomainException("الأوردر عليه تحويل إلكتروني مؤكد بالفعل. حصّل الزيادة نقدًا أو بالبطاقة حتى لا يتكرر تسجيل التحويل.");
            var now = DateTimeOffset.UtcNow;
            var saleKey = $"sale-collect-{request.RequestId}";
            if (!plan.DefersAllMoney && !new EfFinancialJournal(_db).TryStart(saleKey, "sale"))
                throw new CheckoutConflictException("مفتاح العملية المالية هذا مستخدم بالفعل.");

            // An originally unpaid pickup becomes a sale now. An edited, already-paid pickup keeps its
            // original sale/shift and adds only this balance to the current shift's financial ledger.
            if (previouslyPaid == 0)
            {
                order.RegisteredAtUtc = order.CreatedAtUtc;
                order.RegisteredShiftId = order.ShiftId;
                order.CreatedAtUtc = now;
                order.ShiftId = request.ShiftId;
            }
            var combined = CombinePaymentHistory(order, plan, balanceDuePiastres, request.WalletProvider);
            order.PaymentMethod = combined.Method.ToWireString();
            order.SplitPaymentsJson = OrderMapper.SerializeSplits(combined.Splits);
            order.AmountPaidPiastres = checked(order.AmountPaidPiastres + plan.AmountPaid.Piastres);
            order.ChangeDuePiastres = checked(order.ChangeDuePiastres + plan.ChangeDue.Piastres);
            order.IsPaid = plan.IsPaid;
            order.ElectronicPaymentMethod = combined.ElectronicMethod?.ToWireString();
            order.ElectronicPaymentProvider = combined.ElectronicProvider;
            order.ElectronicPaymentAmountPiastres = combined.ElectronicAmountPiastres;
            order.ElectronicPaymentStatus = combined.ElectronicStatus;
            order.AwaitingCollection = false;
            order.CollectionRequestId = request.RequestId;
            order.CollectedBy = cashierUser.Name;
            // Workflow redesign (owner, 2026-11-24): the customer is at the counter - paying is collecting. The bag is
            // handed over in this same step and the pickup's life ends (its receipt prints after the commit).
            order.HandedOverAtUtc = now;
            order.HandedOverBy = cashierUser.Name;
            order.Status = OrderStatus.Completed.ToWireString();

            if (paidPickupBaseline is not null)
            {
                var adjustment = PaidPickupAccounting.Difference(paidPickupBaseline, order, plan, balanceDuePiastres);
                _db.AuditEvents.Add(new AuditEventEntity
                {
                    Id = PaidPickupAccounting.CollectionId(request.RequestId),
                    UserId = cashierUser.Id,
                    UserName = cashierUser.Name,
                    UserRole = cashierUser.Role,
                    Action = $"تحصيل زيادة أوردر استلام {order.OrderNumber}",
                    Category = "order",
                    Details = "فرق تعديل أوردر الاستلام سُجل في وردية التحصيل فقط.",
                    Severity = "normal",
                    TimestampUtc = now,
                    ShiftId = request.ShiftId,
                    PreviousValue = JsonSerializer.Serialize(paidPickupBaseline),
                    NewValue = JsonSerializer.Serialize(adjustment),
                    OperationId = request.RequestId,
                    ReferenceId = order.Id,
                });
            }

            if (!plan.DefersAllMoney)
            {
                if (plan.PaymentMethod == PaymentMethod.Multi && plan.SplitPayments is { } legs)
                {
                    var idx = 0;
                    foreach (var leg in legs)
                    {
                        if (leg.Method is PaymentMethod.InstaPay or PaymentMethod.Wallet) { idx++; continue; }
                        _db.TreasuryMovements.Add(OrderMapper.ToEntity(TreasuryMovementFactory.BuildSaleMovement($"tm-{Guid.NewGuid():N}",
                            $"op-{Guid.NewGuid():N}", $"collect-{request.RequestId}-{idx}", order.Id,
                            leg.Method, leg.Amount, businessDayId, request.ShiftId, cashierUser.Name, now)));
                        idx++;
                    }
                }
                else
                {
                    _db.TreasuryMovements.Add(OrderMapper.ToEntity(TreasuryMovementFactory.BuildSaleMovement($"tm-{Guid.NewGuid():N}",
                        $"op-{Guid.NewGuid():N}", $"collect-{request.RequestId}", order.Id,
                        plan.PaymentMethod, balanceDue, businessDayId, request.ShiftId, cashierUser.Name, now)));
                }
                new EfFinancialJournal(_db).Complete(saleKey);

                // Owner, 2026-12-11: a pickup paid in cash at the till opens the drawer too (see CashSaleDrawer).
                if (Falah.Infrastructure.CashDrawer.CashSaleDrawer.TakesCash(plan.PaymentMethod, plan.SplitPayments, balanceDue))
                    Falah.Infrastructure.CashDrawer.CashSaleDrawer.Queue(_db, $"cash-drawer-collect-{request.RequestId}", request.ShiftId,
                        $"تحصيل نقدي - أوردر {order.OrderNumber}", cashierUser.Name, now);
            }

            _auditLog.Append(new AuditEvent(
                $"audit-collect-{order.Id}", cashierUser.Id, cashierUser.Name, cashierUser.Role,
                $"تحصيل طلب استلام {order.OrderNumber}", "order",
                // «زيادة» only for the balance of an edited pickup that was paid before; an ordinary pickup pays its whole total here.
                previouslyPaid > 0
                    ? $"العميل دفع {balanceDuePiastres} قرش زيادة عند الاستلام ({order.PaymentMethod})"
                    : $"العميل دفع {order.TotalPiastres} قرش ({order.PaymentMethod}) وهو بيستلم", "normal", now,
                ShiftId: request.ShiftId, ReferenceId: order.Id));

            await _db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return ToResult(order, wasReplayed: false);
        }
        catch (Exception ex) when (ex is DbUpdateException or CheckoutConflictException)
        {
            await transaction.RollbackAsync(ct);
            if (await FindPaidByAsync(request.RequestId, ct) is { } conflictReplay) return ToResult(conflictReplay, wasReplayed: true);
            throw new CheckoutConflictException("الطلب ده اتحصّل من جهاز تاني في نفس اللحظة. افتح الطلب تاني وشوف حالته.");
        }
    }

    private Task<OrderEntity?> FindPaidByAsync(string requestId, CancellationToken ct) =>
        _db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.CollectionRequestId == requestId, ct);

    private static CombinedPayment CombinePaymentHistory(OrderEntity order, CheckoutRules.CollectionPlan added,
        long amountDuePiastres, string? walletProvider)
    {
        var legs = new List<PaymentSplit>();
        if (order.SplitPaymentsJson is { Length: > 0 })
        {
            var previous = JsonSerializer.Deserialize<List<StoredSplit>>(order.SplitPaymentsJson) ?? new();
            legs.AddRange(previous.Select(p => new PaymentSplit(OrderEnumMapping.ParsePaymentMethod(p.method), Money.FromPiastres(p.amountPiastres))));
        }
        else
        {
            var previousNet = Math.Max(0, order.AmountPaidPiastres - order.ChangeDuePiastres);
            if (previousNet > 0)
                legs.Add(new PaymentSplit(OrderEnumMapping.ParsePaymentMethod(order.PaymentMethod), Money.FromPiastres(previousNet)));
        }

        if (added.PaymentMethod == PaymentMethod.Multi && added.SplitPayments is { } addedLegs)
            legs.AddRange(addedLegs);
        else
            legs.Add(new PaymentSplit(added.PaymentMethod, Money.FromPiastres(amountDuePiastres)));

        var merged = legs.GroupBy(l => l.Method).Select(g => new PaymentSplit(g.Key, Money.FromPiastres(g.Sum(x => x.Amount.Piastres)))).ToList();
        var electronicMethods = merged.Where(l => l.Method is PaymentMethod.InstaPay or PaymentMethod.Wallet).ToList();
        if (electronicMethods.Count > 1)
            throw new DomainException("لا يمكن إضافة طريقة تحويل إلكتروني مختلفة على أوردر مدفوع بتحويل. استخدم نفس طريقة التحويل أو وسيلة نقدية/بطاقة.");

        var method = merged.Count == 1 ? merged[0].Method : PaymentMethod.Multi;
        var savedSplits = method == PaymentMethod.Multi ? merged : null;
        PaymentMethod? electronicMethod = null;
        string? provider = null, status = null;
        long? electronicAmount = null;
        if (electronicMethods.Count == 1)
        {
            var leg = electronicMethods[0];
            electronicMethod = leg.Method;
            provider = leg.Method == PaymentMethod.Wallet
                ? (added.ElectronicLeg?.Method == leg.Method ? added.ElectronicLeg.Provider : order.ElectronicPaymentProvider)
                : null;
            electronicAmount = leg.Amount.Piastres;
            status = added.ElectronicLeg?.Method == leg.Method ? added.ElectronicLeg.Status.ToWireString() : order.ElectronicPaymentStatus;
        }
        return new CombinedPayment(method, savedSplits, electronicMethod, provider, electronicAmount, status);
    }

    private sealed record StoredSplit(string method, long amountPiastres);
    private sealed record CombinedPayment(PaymentMethod Method, IReadOnlyList<PaymentSplit>? Splits,
        PaymentMethod? ElectronicMethod, string? ElectronicProvider, long? ElectronicAmountPiastres, string? ElectronicStatus);

    private static CheckoutOrderResult ToResult(OrderEntity entity, bool wasReplayed) => new(
        entity.Id, entity.OrderNumber, entity.SequenceNumber, entity.TotalPiastres, entity.AmountPaidPiastres,
        entity.ChangeDuePiastres, entity.Status, entity.IsPaid, entity.ElectronicPaymentStatus, wasReplayed);
}
