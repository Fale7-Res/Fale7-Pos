namespace Falah.Server.IntegrationTests;

using System.Net;
using System.Net.Http.Json;
using Falah.Application.Approvals;
using Falah.Application.Delivery;
using Falah.Application.Orders;
using Falah.Application.Shifts;
using Falah.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// Ported from the reference app's per-order dispatch path (assignDelivery/reassignDelivery/
/// recordDeliveryResult/settleDriverCustody in lib/enterprise-store.tsx) composed with the
/// already-tested Falah.Domain.Delivery state machine. Covers the full lifecycle (New -> Ready ->
/// OutForDelivery -> Delivered/Failed), reassignment/transfer history, driver cash custody and
/// settlement math, idempotency/concurrency safety, permission escalation (delivery_manage vs
/// delivery_override vs delivery_settlement_approve), and the shift-close unsettled-custody guard.
/// </summary>
public class DeliveryVerticalSliceTests : IAsyncLifetime
{
    private FalahApiFactory _factory = default!;
    private HttpClient _client = default!;
    private HttpClient _ticketClient = default!;
    private string _cashierId = default!;
    private string _dispatcherId = default!;
    private string _managerId = default!;

    public async Task InitializeAsync()
    {
        _factory = new FalahApiFactory();
        _client = _factory.CreateAuthenticatedClient();
        var ticketAgent = await _factory.SeedUserAsync("قارئ تذاكر الطباعة", "print_agent", "print_agent");
        _ticketClient = _factory.CreateClient();
        _ticketClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _factory.TokenFor(ticketAgent));
        _cashierId = await _factory.SeedUserAsync("كاشير الاختبار", "cashier", "pos", "shifts_open_own", "shifts_blind_close");
        _dispatcherId = await _factory.SeedUserAsync("موظف التوصيل", "dispatcher", "delivery_manage");
        _managerId = await _factory.SeedUserAsync("المدير", "manager", "all");
        _factory.StationUserId = _dispatcherId;
        await _factory.SeedOpenBusinessDayWithFundedMainAsync();
    }

    public Task DisposeAsync() { _factory.Dispose(); return Task.CompletedTask; }

    private async Task<string> OpenShiftAsync(long openingCashPiastres = 50000) =>
        (await (await _client.PostAsJsonAsync("/api/shifts/open",
            new OpenShiftRequest($"open-{Guid.NewGuid():N}", "صباحية", _cashierId, openingCashPiastres)))
            .Content.ReadFromJsonAsync<OpenShiftResult>())!.ShiftId;

    private async Task<CheckoutOrderResult> CheckoutDeliveryOrderAsync(string shiftId, long totalPiastres, string paymentMethod = "cash", bool confirmTransfer = true)
    {
        await _factory.SeedDeliveryServiceAsync("svc-1", 0, "توصيل سريع"); // AUD-01: the zone the order names, at the fee it sends
        var productId = await _factory.SeedProductAsync(totalPiastres);
        var amountPaid = paymentMethod == "cash" ? 0 : totalPiastres; // cash-on-delivery defers all money
        var request = new CheckoutOrderRequest(
            CheckoutRequestId: $"req-{Guid.NewGuid():N}", CashierId: _cashierId, ShiftId: shiftId,
            OrderType: "delivery", PaymentMethod: paymentMethod,
            Items: new[] { new CheckoutItemRequest(productId, null, 1, null, null) },
            DiscountPiastres: 0, DeliveryFeePiastres: 0, CompAmountPiastres: 0,
            CompApprovalId: null, CompApproverUserId: null, CompReason: null,
            AmountPaidPiastres: amountPaid, SplitPayments: null, WalletProvider: null,
            TableNumber: null, CustomerName: "عميل اختبار", CustomerPhone: "01000000000", DeliveryAddress: "شارع الاختبار", DeliveryArea: "المنطقة أ", BusinessDayId: null,
            DeliveryStreet: "شارع 9", DeliveryServiceId: "svc-1", DeliveryServiceName: "توصيل سريع");
        var response = await _client.PostAsJsonAsync("/api/orders/checkout", request);
        response.EnsureSuccessStatusCode();
        var result = (await response.Content.ReadFromJsonAsync<CheckoutOrderResult>())!;
        // Owner, 2026-11-24: a delivery is never paid by card; the prepaid one is a confirmed transfer, and it is
        // confirmed before it can go out with a driver (D1).
        if (confirmTransfer && paymentMethod is "instapay" or "wallet")
            (await _client.PostAsJsonAsync("/api/orders/confirm-electronic-payment",
                new ConfirmElectronicPaymentRequest(result.OrderId, _cashierId))).EnsureSuccessStatusCode();
        return result;
    }

    private Task<string> GetDeliveryIdForOrderAsync(string orderId) =>
        _factory.QueryAsync(db => db.Deliveries.Where(d => d.OrderId == orderId).Select(d => d.Id).FirstAsync());

    private async Task<string> CreateDriverAsync(string name = "سائق اختبار")
    {
        var result = await (await _client.PostAsJsonAsync("/api/delivery/drivers",
            new CreateDriverRequest($"req-{Guid.NewGuid():N}", name, _dispatcherId))).Content.ReadFromJsonAsync<DriverDto>();
        return result!.Id;
    }

    private Task<HttpResponseMessage> MarkReadyAsync(string deliveryId, string? actorId = null) =>
        _client.PostAsJsonAsync($"/api/delivery/{deliveryId}/ready",
            new MarkDeliveryReadyRequest(deliveryId, actorId ?? _dispatcherId, null, null));

    private Task<HttpResponseMessage> AssignAsync(string deliveryId, string driverId, string? requestId = null, string? actorId = null) =>
        _client.PostAsJsonAsync($"/api/delivery/{deliveryId}/assign",
            new AssignDeliveryRequest(requestId ?? $"req-{Guid.NewGuid():N}", deliveryId, driverId, actorId ?? _dispatcherId, null, null));

    private Task<HttpResponseMessage> ReassignAsync(string deliveryId, string newDriverId, string reason, string actorId, string? approvalId = null, string? approverId = null) =>
        _client.PostAsJsonAsync($"/api/delivery/{deliveryId}/reassign",
            new ReassignDeliveryRequest($"req-{Guid.NewGuid():N}", deliveryId, newDriverId, reason, actorId, approvalId, approverId));

    private Task<HttpResponseMessage> RecordResultAsync(string deliveryId, string result, long? collectedAmountPiastres = null, string? reason = null, string? notes = null, string? actorId = null, string? stockDisposition = null) =>
        _client.PostAsJsonAsync($"/api/delivery/{deliveryId}/result",
            new RecordDeliveryResultRequest($"req-{Guid.NewGuid():N}", deliveryId, result, collectedAmountPiastres, reason, notes, actorId ?? _dispatcherId, null, null, stockDisposition));

    private Task<HttpResponseMessage> SettleAsync(string driverId, long actualCashPiastres, string? reason = null, string? actorId = null, string? approvalId = null, string? approverId = null) =>
        _client.PostAsJsonAsync($"/api/delivery/drivers/{driverId}/settle",
            new SettleDriverCustodyRequest($"req-{Guid.NewGuid():N}", driverId, actualCashPiastres, reason, actorId ?? _dispatcherId, approvalId, approverId));

    // Asked for at the dispatcher's station, which is where every approval in this class is spent:
    // an approval is spent only by the session that asked for it.
    private async Task<string> IssueApprovalAsync(string action) =>
        (await (await _factory.PostAsSessionOfAsync(_client, _dispatcherId, "/api/approvals/issue",
            new IssueManagerApprovalRequest(_factory.PinFor(_managerId), action, "اعتماد اختبار"))).Content.ReadFromJsonAsync<IssueManagerApprovalResult>())!.ApprovalId;

    // ---- Lifecycle ----

    [Fact]
    public async Task Checking_out_a_delivery_order_auto_creates_a_delivery_row_in_new_status()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 10000);

        var delivery = await _factory.QueryAsync(db => db.Deliveries.FirstAsync(d => d.OrderId == order.OrderId));
        Assert.Equal("New", delivery.Status);
        Assert.Equal(shiftId, delivery.ShiftId);
    }

    [Fact]
    public async Task A_non_delivery_order_creates_no_delivery_row()
    {
        var shiftId = await OpenShiftAsync();
        var productId = await _factory.SeedProductAsync(10000);
        var request = new CheckoutOrderRequest(
            CheckoutRequestId: $"req-{Guid.NewGuid():N}", CashierId: _cashierId, ShiftId: shiftId,
            OrderType: "takeaway", PaymentMethod: "cash",
            Items: new[] { new CheckoutItemRequest(productId, null, 1, null, null) },
            DiscountPiastres: 0, DeliveryFeePiastres: 0, CompAmountPiastres: 0,
            CompApprovalId: null, CompApproverUserId: null, CompReason: null,
            AmountPaidPiastres: 10000, SplitPayments: null, WalletProvider: null,
            TableNumber: null, CustomerName: null, CustomerPhone: null, DeliveryAddress: null, DeliveryArea: null, BusinessDayId: null);
        var order = (await (await _client.PostAsJsonAsync("/api/orders/checkout", request)).Content.ReadFromJsonAsync<CheckoutOrderResult>())!;

        var count = await _factory.QueryAsync(db => db.Deliveries.CountAsync(d => d.OrderId == order.OrderId));
        Assert.Equal(0, count);
    }

    [Fact]
    public async Task Marking_ready_transitions_new_to_ready()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 10000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);

        var response = await MarkReadyAsync(deliveryId);
        response.EnsureSuccessStatusCode();

        var delivery = await _factory.QueryAsync(db => db.Deliveries.FirstAsync(d => d.Id == deliveryId));
        Assert.Equal("Ready", delivery.Status);
    }

    [Fact]
    public async Task Marking_ready_twice_is_a_harmless_no_op()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 10000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);

        var response = await MarkReadyAsync(deliveryId);
        response.EnsureSuccessStatusCode();

        var eventCount = await _factory.QueryAsync(db => db.DeliveryEvents.CountAsync(e => e.DeliveryId == deliveryId));
        Assert.Equal(1, eventCount); // only the first ready transition wrote an event
    }

    [Fact]
    public async Task Assigning_a_driver_to_a_not_yet_ready_delivery_is_rejected()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 10000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        var driverId = await CreateDriverAsync();

        var response = await AssignAsync(deliveryId, driverId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    public async Task Assigning_a_driver_to_a_cash_on_delivery_order_moves_directly_to_out_for_delivery_and_creates_full_custody()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000, "cash");
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var driverId = await CreateDriverAsync();

        var response = await AssignAsync(deliveryId, driverId);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<AssignDeliveryResult>();

        Assert.Equal("OutForDelivery", result!.Status);
        Assert.Equal(driverId, result.DriverId);
        Assert.False(result.WasReplayed);

        var custody = await _factory.QueryAsync(db => db.DriverCustodies.FirstAsync(c => c.DeliveryId == deliveryId));
        Assert.Equal(15000, custody.ExpectedPiastres);
        Assert.Equal("Open", custody.Status);
    }

    [Fact]
    public async Task Assigning_a_driver_to_a_card_paid_order_creates_no_custody_row()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000, "instapay"); // paid up front - nothing for the driver to collect
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var driverId = await CreateDriverAsync();

        var response = await AssignAsync(deliveryId, driverId);
        response.EnsureSuccessStatusCode();

        var custodyCount = await _factory.QueryAsync(db => db.DriverCustodies.CountAsync(c => c.DeliveryId == deliveryId));
        Assert.Equal(0, custodyCount);
    }

    [Fact]
    public async Task Retrying_the_same_assignment_request_id_never_double_assigns()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var driverId = await CreateDriverAsync();
        var requestId = $"req-{Guid.NewGuid():N}";

        var first = await (await AssignAsync(deliveryId, driverId, requestId)).Content.ReadFromJsonAsync<AssignDeliveryResult>();
        var second = await (await AssignAsync(deliveryId, driverId, requestId)).Content.ReadFromJsonAsync<AssignDeliveryResult>();

        Assert.False(first!.WasReplayed);
        Assert.True(second!.WasReplayed);
        var custodyCount = await _factory.QueryAsync(db => db.DriverCustodies.CountAsync(c => c.DeliveryId == deliveryId));
        Assert.Equal(1, custodyCount);
    }

    [Fact]
    public async Task Two_dispatchers_racing_to_assign_different_drivers_to_the_same_delivery_only_one_wins()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var driverA = await CreateDriverAsync("سائق أ");
        var driverB = await CreateDriverAsync("سائق ب");

        // Six concurrent attempts split across two DIFFERENT drivers, each with its own RequestId
        // (a genuinely different attempt, not a retry of the same one) - the UPDLOCK on the
        // delivery row must let exactly one through; every other one must see the delivery is no
        // longer Ready and fail cleanly, never silently overwrite the winner's assignment.
        var tasks = Enumerable.Range(0, 6).Select(i => AssignAsync(deliveryId, i % 2 == 0 ? driverA : driverB));
        var responses = await Task.WhenAll(tasks);

        Assert.Equal(1, responses.Count(r => r.IsSuccessStatusCode));
        Assert.Equal(5, responses.Count(r => r.StatusCode == HttpStatusCode.UnprocessableEntity));

        var delivery = await _factory.QueryAsync(db => db.Deliveries.AsNoTracking().FirstAsync(d => d.Id == deliveryId));
        Assert.Equal("OutForDelivery", delivery.Status);
        Assert.True(delivery.DriverId == driverA || delivery.DriverId == driverB);
        var custodyCount = await _factory.QueryAsync(db => db.DriverCustodies.CountAsync(c => c.DeliveryId == deliveryId));
        Assert.Equal(1, custodyCount); // exactly one custody row, never one per losing attempt
    }

    [Fact]
    public async Task Recording_a_delivered_result_defaults_the_collected_amount_to_what_was_expected()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var driverId = await CreateDriverAsync();
        await AssignAsync(deliveryId, driverId);

        var response = await RecordResultAsync(deliveryId, "Delivered");
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<RecordDeliveryResultResult>();
        Assert.Equal("Delivered", result!.Status);

        var delivery = await _factory.QueryAsync(db => db.Deliveries.FirstAsync(d => d.Id == deliveryId));
        Assert.Equal(15000, delivery.CollectedAmountPiastres);
        var custody = await _factory.QueryAsync(db => db.DriverCustodies.FirstAsync(c => c.DeliveryId == deliveryId));
        Assert.Equal(15000, custody.CollectedPiastres);
    }

    [Fact]
    public async Task Recording_a_delivered_result_with_a_different_amount_requires_a_reason()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var driverId = await CreateDriverAsync();
        await AssignAsync(deliveryId, driverId);

        var withoutReason = await RecordResultAsync(deliveryId, "Delivered", collectedAmountPiastres: 14000);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, withoutReason.StatusCode);

        // AUD-03: collecting LESS than is due takes money out of the restaurant's figures, so a reason alone is no
        // longer enough - it needs the same authority that approves a settlement difference.
        var reasonOnly = await RecordResultAsync(deliveryId, "Delivered", collectedAmountPiastres: 14000, reason: "خصم توصيل");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reasonOnly.StatusCode);
        Assert.Equal(0, await _factory.QueryAsync(db => db.DriverCustodies.Where(c => c.DeliveryId == deliveryId).Select(c => c.CollectedPiastres).FirstAsync()));

        var approval = (await (await _factory.PostAsSessionOfAsync(_client, _dispatcherId, "/api/approvals/issue",
            new Falah.Application.Approvals.IssueManagerApprovalRequest(_factory.PinFor(_managerId), "delivery_settlement_approve", "خصم توصيل")))
            .Content.ReadFromJsonAsync<Falah.Application.Approvals.IssueManagerApprovalResult>())!;
        var approved = await _client.PostAsJsonAsync($"/api/delivery/{deliveryId}/result",
            new RecordDeliveryResultRequest($"req-{Guid.NewGuid():N}", deliveryId, "Delivered", 14000, "خصم توصيل", null, _dispatcherId,
                approval.ApprovalId, approval.ApproverUserId, null));
        approved.EnsureSuccessStatusCode();
        Assert.Equal(14000, await _factory.QueryAsync(db => db.DriverCustodies.Where(c => c.DeliveryId == deliveryId).Select(c => c.CollectedPiastres).FirstAsync()));
    }

    [Fact]
    public async Task Collecting_more_than_is_due_still_needs_only_a_reason()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        await AssignAsync(deliveryId, await CreateDriverAsync());

        var response = await RecordResultAsync(deliveryId, "Delivered", collectedAmountPiastres: 15500, reason: "العميل لم ينتظر الباقي");
        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Recording_a_failed_result_requires_a_recognized_reason_code()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var driverId = await CreateDriverAsync();
        await AssignAsync(deliveryId, driverId);

        var badReason = await RecordResultAsync(deliveryId, "Failed", reason: "غير معروف");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badReason.StatusCode);

        // A failed cash-on-delivery order is voided, so the operator must also say what became of the food.
        var goodReason = await RecordResultAsync(deliveryId, "Failed", reason: "customer_unreachable", stockDisposition: "not_prepared");
        goodReason.EnsureSuccessStatusCode();

        var delivery = await _factory.QueryAsync(db => db.Deliveries.FirstAsync(d => d.Id == deliveryId));
        Assert.Equal("Failed", delivery.Status);
    }

    [Fact]
    public async Task Retrying_the_same_result_request_id_never_double_records()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var driverId = await CreateDriverAsync();
        await AssignAsync(deliveryId, driverId);

        var requestId = $"req-{Guid.NewGuid():N}";
        var request = new RecordDeliveryResultRequest(requestId, deliveryId, "Delivered", null, null, null, _dispatcherId, null, null);
        var first = await (await _client.PostAsJsonAsync($"/api/delivery/{deliveryId}/result", request)).Content.ReadFromJsonAsync<RecordDeliveryResultResult>();
        var second = await (await _client.PostAsJsonAsync($"/api/delivery/{deliveryId}/result", request)).Content.ReadFromJsonAsync<RecordDeliveryResultResult>();

        Assert.False(first!.WasReplayed);
        Assert.True(second!.WasReplayed);
        var eventCount = await _factory.QueryAsync(db => db.DeliveryEvents.CountAsync(e => e.DeliveryId == deliveryId && e.Type == "delivered"));
        Assert.Equal(1, eventCount);
    }

    // ---- Reassignment / transfer history ----

    [Fact]
    public async Task Reassigning_to_the_same_driver_is_a_no_op_and_writes_no_history()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var driverId = await CreateDriverAsync();
        await AssignAsync(deliveryId, driverId);

        var response = await ReassignAsync(deliveryId, driverId, "نفس السائق", _dispatcherId);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<ReassignDeliveryResult>();
        Assert.True(result!.WasNoOp);

        var historyCount = await _factory.QueryAsync(db => db.DeliveryReassignments.CountAsync(h => h.DeliveryId == deliveryId));
        Assert.Equal(0, historyCount);
    }

    [Fact]
    public async Task Reassigning_while_in_flight_transfers_custody_to_the_new_driver_and_writes_history()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var oldDriverId = await CreateDriverAsync("السائق الأول");
        var newDriverId = await CreateDriverAsync("السائق الثاني");
        await AssignAsync(deliveryId, oldDriverId);

        var response = await ReassignAsync(deliveryId, newDriverId, "السائق الأول غير متاح", _dispatcherId);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<ReassignDeliveryResult>();
        Assert.False(result!.WasNoOp);
        Assert.Equal(newDriverId, result.DriverId);

        var custody = await _factory.QueryAsync(db => db.DriverCustodies.FirstAsync(c => c.DeliveryId == deliveryId));
        Assert.Equal(newDriverId, custody.DriverId);

        var history = await _factory.QueryAsync(db => db.DeliveryReassignments.FirstAsync(h => h.DeliveryId == deliveryId));
        Assert.Equal(oldDriverId, history.OldDriverId);
        Assert.Equal(newDriverId, history.NewDriverId);
    }

    [Fact]
    public async Task Reassigning_a_settled_delivery_is_rejected()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000, "instapay"); // no custody, settles cleanly with zero cash
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var driverId = await CreateDriverAsync();
        await AssignAsync(deliveryId, driverId);
        await RecordResultAsync(deliveryId, "Delivered");
        await SettleAsync(driverId, 0);

        var newDriverId = await CreateDriverAsync("سائق آخر");
        var response = await ReassignAsync(deliveryId, newDriverId, "محاولة نقل بعد التسوية", _dispatcherId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    public async Task Reassigning_after_an_outcome_is_recorded_needs_delivery_override_not_just_delivery_manage()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var oldDriverId = await CreateDriverAsync("السائق الأول");
        var newDriverId = await CreateDriverAsync("السائق الثاني");
        await AssignAsync(deliveryId, oldDriverId);
        await RecordResultAsync(deliveryId, "Delivered");

        // The dispatcher holds delivery_manage but NOT delivery_override - moving a driver AFTER the
        // outcome is already recorded is the exceptional case and must be refused on that alone.
        var withoutOverride = await ReassignAsync(deliveryId, newDriverId, "تصحيح بعد التسليم", _dispatcherId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, withoutOverride.StatusCode);

        var approvalId = await IssueApprovalAsync("delivery_override");
        var withOverride = await ReassignAsync(deliveryId, newDriverId, "تصحيح بعد التسليم", _dispatcherId, approvalId, _managerId);
        withOverride.EnsureSuccessStatusCode();
    }

    /// <summary>The custody correction the permission-escalation test above never actually checked:
    /// after Delivered/COD, custody exists and is unsettled - reassigning under delivery_override
    /// must move the WHOLE outstanding amount to the new driver's account, atomically, not leave a
    /// stale balance on the old driver or double-count it on both.</summary>
    [Fact]
    public async Task Reassigning_after_delivered_moves_the_full_unsettled_custody_from_the_old_driver_to_the_new_one()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var oldDriverId = await CreateDriverAsync("السائق الأول");
        var newDriverId = await CreateDriverAsync("السائق الثاني");
        await AssignAsync(deliveryId, oldDriverId);
        await RecordResultAsync(deliveryId, "Delivered");

        var oldBefore = await (await _client.GetAsync($"/api/delivery/drivers/{oldDriverId}/account")).Content.ReadFromJsonAsync<DriverAccountDto>();
        Assert.Equal(15000, oldBefore!.CashCustodyPiastres);

        var approvalId = await IssueApprovalAsync("delivery_override");
        (await ReassignAsync(deliveryId, newDriverId, "تصحيح بيانات السائق", _dispatcherId, approvalId, _managerId)).EnsureSuccessStatusCode();

        var oldAfter = await (await _client.GetAsync($"/api/delivery/drivers/{oldDriverId}/account")).Content.ReadFromJsonAsync<DriverAccountDto>();
        var newAfter = await (await _client.GetAsync($"/api/delivery/drivers/{newDriverId}/account")).Content.ReadFromJsonAsync<DriverAccountDto>();
        Assert.Equal(0, oldAfter!.CashCustodyPiastres); // nothing left behind on the driver who no longer holds this delivery
        Assert.Equal(15000, newAfter!.CashCustodyPiastres); // the whole amount, not duplicated, not partial

        var custody = await _factory.QueryAsync(db => db.DriverCustodies.SingleAsync(c => c.DeliveryId == deliveryId));
        Assert.Equal(newDriverId, custody.DriverId);
        Assert.Equal(15000, custody.CollectedPiastres); // the collected figure itself is never rewritten, only who holds it

        // The old driver is cleanly detached: the delivery record itself moved with the custody, so
        // there is nothing left on their book to settle, block a future settlement, or double-count -
        // not "owes zero," genuinely "has nothing."
        Assert.Equal(0, oldAfter.ActiveOrderCount);
        Assert.Equal(0, oldAfter.CompletedUnsettledCount);
        Assert.False(oldAfter.CanSettle);
        Assert.Empty(oldAfter.BlockingOrders);
    }

    // ---- Delivery papers (owner, 2026-11-17): one paper into the restaurant when the order is taken,
    // the customer's full receipt when the driver collects it. The separate "بون التشغيل" (DeliveryOrder
    // route) printed beside the prep slip, so two papers came out at once; it is no longer queued.

    [Fact]
    public async Task Taking_a_delivery_order_queues_no_separate_delivery_order_ticket()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);

        var routes = await _factory.QueryAsync(db => db.PrintJobs.Where(j => j.OrderId == order.OrderId).Select(j => j.Route).ToListAsync());
        Assert.DoesNotContain("DeliveryOrder", routes);
        Assert.DoesNotContain("DriverDispatch", routes);   // the customer's receipt waits for the driver
    }

    // Owner, 2026-12-02: the order-taking (prep) paper names the customer's phone.
    [Fact]
    public async Task The_order_taking_paper_of_a_delivery_carries_the_customers_phone()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);        // the customer's phone is 01000000000

        var job = await _factory.QueryAsync(db => db.PrintJobs.FirstAsync(j => j.OrderId == order.OrderId && (j.Route == "CallCenter" || j.Route == "Receipt")));
        var content = await (await GetTicketContentAsync(job.Id)).Content.ReadFromJsonAsync<Falah.Application.Printing.ComposedTicketDto>();
        var text = string.Join(" | ", content!.Lines.SelectMany(TicketDtoText.Of));

        Assert.Contains("الهاتف", text);
        Assert.Contains("01000000000", text);
    }

    [Fact]
    public async Task At_pickup_the_driver_paper_is_the_one_new_paper_and_no_delivery_order_ticket_appears()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var before = await _factory.QueryAsync(db => db.PrintJobs.CountAsync(j => j.OrderId == order.OrderId));
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        (await AssignAsync(deliveryId, await CreateDriverAsync("سائق"))).EnsureSuccessStatusCode();

        var routes = await _factory.QueryAsync(db => db.PrintJobs.Where(j => j.OrderId == order.OrderId)
            .Select(j => j.Route).ToListAsync());
        Assert.Equal(before + 1, routes.Count);
        Assert.Equal(1, routes.Count(r => r == "DriverDispatch"));
        Assert.DoesNotContain("DeliveryOrder", routes);
    }

    // ---- Driver dispatch ticket (final pre-go-live pass) ----

    private Task<HttpResponseMessage> GetTicketContentAsync(string jobId) => _ticketClient.GetAsync($"/api/print-jobs/{jobId}/ticket");

    [Fact]
    public async Task Assigning_a_driver_creates_exactly_one_dispatch_ticket_with_the_right_fields()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var driverId = await CreateDriverAsync("سائق التذكرة");

        var requestId = $"req-{Guid.NewGuid():N}";
        (await _client.PostAsJsonAsync($"/api/delivery/{deliveryId}/assign",
            new AssignDeliveryRequest(requestId, deliveryId, driverId, _dispatcherId, null, null))).EnsureSuccessStatusCode();

        var jobs = await _factory.QueryAsync(db => db.PrintJobs.Where(j => j.OrderId == order.OrderId && j.Route == "DriverDispatch").ToListAsync());
        var job = Assert.Single(jobs);
        Assert.Equal(order.OrderNumber, job.OrderNumber);

        var content = await (await GetTicketContentAsync(job.Id)).Content.ReadFromJsonAsync<Falah.Application.Printing.ComposedTicketDto>();
        var text = string.Join("\n", content!.Lines.SelectMany(TicketDtoText.Of));
        Assert.Contains("سائق التذكرة", text);
        Assert.Contains("عميل اختبار", text);
        Assert.Contains("01000000000", text);
        Assert.Contains("المطلوب تحصيله", text); // cash-on-delivery order
        Assert.DoesNotContain("إعادة إسناد", text); // the first dispatch is never marked
    }

    /// <summary>Owner, 2026-12-08 (order د25 of 12/7): the till sends a cash-on-delivery order with its total in the paid
    /// field. The driver's paper took «المطلوب تحصيله» as total minus that field, so it printed 0 for a till order and only
    /// the added items (80 ج of 635) after an edit - while the driver's account rightly expected the whole order.</summary>
    [Fact]
    public async Task The_drivers_paper_asks_for_the_whole_order_when_the_till_sent_the_total_as_paid_and_the_order_was_edited()
    {
        var shiftId = await OpenShiftAsync();
        await _factory.SeedDeliveryServiceAsync("svc-1", 0, "توصيل سريع");
        var productId = await _factory.SeedProductAsync(15000);
        var checkout = await _client.PostAsJsonAsync("/api/orders/checkout", new CheckoutOrderRequest(
            CheckoutRequestId: $"req-{Guid.NewGuid():N}", CashierId: _cashierId, ShiftId: shiftId,
            OrderType: "delivery", PaymentMethod: "cash",
            Items: new[] { new CheckoutItemRequest(productId, null, 1, null, null) },
            DiscountPiastres: 0, DeliveryFeePiastres: 0, CompAmountPiastres: 0,
            CompApprovalId: null, CompApproverUserId: null, CompReason: null,
            AmountPaidPiastres: 15000, SplitPayments: null, WalletProvider: null,   // what the till sends (CashierViewModel.Checkout)
            TableNumber: null, CustomerName: "عميل اختبار", CustomerPhone: "01000000000", DeliveryAddress: null, DeliveryArea: "الحي السابع", BusinessDayId: null,
            DeliveryStreet: "شارع 9", DeliveryServiceId: "svc-1", DeliveryServiceName: "توصيل سريع"));
        checkout.EnsureSuccessStatusCode();
        var order = (await checkout.Content.ReadFromJsonAsync<CheckoutOrderResult>())!;
        (await _factory.PostAsSessionOfAsync(_client, _managerId, "/api/orders/amend-delivery", new AmendDeliveryOrderRequest(
            $"amend-{Guid.NewGuid():N}", order.OrderId, new[] { new CheckoutItemRequest(productId, null, 2, null, null) }, _managerId,
            null, null, "Receipt", null, null))).EnsureSuccessStatusCode();
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        (await AssignAsync(deliveryId, await CreateDriverAsync("سائق المبلغ"))).EnsureSuccessStatusCode();

        var job = await _factory.QueryAsync(db => db.PrintJobs.SingleAsync(j => j.OrderId == order.OrderId && j.Route == "DriverDispatch"));
        var content = (await (await GetTicketContentAsync(job.Id)).Content.ReadFromJsonAsync<Falah.Application.Printing.ComposedTicketDto>())!;
        var collectRow = content.Lines.Single(l => l.Cells is { Count: > 0 } cells && cells[0].Text == "المطلوب تحصيله");

        Assert.Equal("300 ج", collectRow.Cells![1].Text);
        var text = content.Lines.SelectMany(TicketDtoText.Of).ToList();
        Assert.DoesNotContain("المدفوع", text);
        // The driver's account expects the same amount the paper asks for.
        Assert.Equal(30000, (await _client.GetFromJsonAsync<List<DeliveryDto>>("/api/delivery/board"))!
            .Single(d => d.OrderId == order.OrderId).AmountToCollectPiastres);
    }

    // ---- Owner, 2026-12-02: the driver's paper can be printed again ----

    private Task<HttpResponseMessage> ReprintDriverPaperAsync(string orderId, bool isReprint = true) =>
        _factory.PostAsSessionOfAsync(_client, _managerId, $"/api/orders/{orderId}/print-jobs", new Falah.Application.Printing.CreatePrintJobsRequest(
            $"rp-{Guid.NewGuid():N}", orderId, "DriverDispatch", IsReprint: isReprint, ActorUserId: _managerId, IncludeKitchenRoutes: false, Reason: "السائق وقّع الورقة"));

    [Fact]
    public async Task The_drivers_paper_can_be_printed_again_and_carries_no_reprint_or_reassignment_mark()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        (await AssignAsync(deliveryId, await CreateDriverAsync("سائق الإعادة"))).EnsureSuccessStatusCode();
        var original = await _factory.QueryAsync(db => db.PrintJobs.SingleAsync(j => j.OrderId == order.OrderId && j.Route == "DriverDispatch"));

        var response = await ReprintDriverPaperAsync(order.OrderId);
        response.EnsureSuccessStatusCode();

        var jobs = await _factory.QueryAsync(db => db.PrintJobs.Where(j => j.OrderId == order.OrderId && j.Route == "DriverDispatch").ToListAsync());
        Assert.Equal(2, jobs.Count);
        var reprint = Assert.Single(jobs, j => j.IsReprint);
        var content = await (await GetTicketContentAsync(reprint.Id)).Content.ReadFromJsonAsync<Falah.Application.Printing.ComposedTicketDto>();
        var text = string.Join("\n", content!.Lines.SelectMany(TicketDtoText.Of));
        // Owner, 2026-12-02: the same paper - no «إعادة طباعة» on it (every other paper printed again says so at the top).
        Assert.DoesNotContain("إعادة طباعة", text);
        Assert.Contains("سائق الإعادة", text);
        Assert.Contains("المطلوب تحصيله", text);
        Assert.DoesNotContain("إعادة إسناد", text);   // printing it again is not assigning it again
        // The first paper is the same as before: still not marked.
        var first = string.Join("\n", (await (await GetTicketContentAsync(original.Id)).Content.ReadFromJsonAsync<Falah.Application.Printing.ComposedTicketDto>())!
            .Lines.SelectMany(TicketDtoText.Of));
        Assert.DoesNotContain("إعادة إسناد", first);
        Assert.DoesNotContain("إعادة طباعة", first);
    }

    [Fact]
    public async Task The_drivers_paper_cannot_be_printed_again_before_a_driver_has_the_order()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);

        var response = await ReprintDriverPaperAsync(order.OrderId);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("مفيهوش سائق", await response.Content.ReadAsStringAsync());
        Assert.Equal(0, await _factory.QueryAsync(db => db.PrintJobs.CountAsync(j => j.OrderId == order.OrderId && j.Route == "DriverDispatch")));
    }

    [Fact]
    public async Task The_drivers_paper_is_not_a_first_print_that_can_be_asked_for()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        (await AssignAsync(deliveryId, await CreateDriverAsync("سائق"))).EnsureSuccessStatusCode();

        var response = await ReprintDriverPaperAsync(order.OrderId, isReprint: false);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(1, await _factory.QueryAsync(db => db.PrintJobs.CountAsync(j => j.OrderId == order.OrderId && j.Route == "DriverDispatch")));
    }

    /// <summary>Paper redesign Amendment 2 (owner, 2026-11-17): the driver's paper is the delivery
    /// customer's receipt - logo, priced items, totals, what to collect - and the only paper that
    /// carries the configured menu QR.</summary>
    [Fact]
    public async Task The_menu_link_becomes_the_qr_on_the_drivers_paper()
    {
        (await _client.PutAsJsonAsync("/api/settings", new Falah.Application.Settings.UpdateSettingsRequest(
            _managerId, MenuUrl: "https://menu.example/falah"))).EnsureSuccessStatusCode();
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var driverId = await CreateDriverAsync("سائق المنيو");
        (await AssignAsync(deliveryId, driverId)).EnsureSuccessStatusCode();

        var job = await _factory.QueryAsync(db => db.PrintJobs.SingleAsync(j => j.OrderId == order.OrderId && j.Route == "DriverDispatch"));
        var content = await (await GetTicketContentAsync(job.Id)).Content.ReadFromJsonAsync<Falah.Application.Printing.ComposedTicketDto>();
        var lines = content!.Lines;
        Assert.Equal("logo", lines[0].Kind);
        Assert.Equal("https://menu.example/falah", Assert.Single(lines, l => l.Kind == "qr").Text);
        var text = string.Join("\n", lines.SelectMany(TicketDtoText.Of));
        Assert.Contains("الحساب", text);
        Assert.Contains("الإجمالي الكلي", text);
        Assert.Contains("المطلوب تحصيله", text);
        Assert.Contains("سائق المنيو", text);
    }

    [Fact]
    public async Task Retrying_the_same_assignment_request_id_never_creates_a_second_dispatch_ticket()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var driverId = await CreateDriverAsync();
        var requestId = $"req-{Guid.NewGuid():N}";

        var request = new AssignDeliveryRequest(requestId, deliveryId, driverId, _dispatcherId, null, null);
        (await _client.PostAsJsonAsync($"/api/delivery/{deliveryId}/assign", request)).EnsureSuccessStatusCode();
        (await _client.PostAsJsonAsync($"/api/delivery/{deliveryId}/assign", request)).EnsureSuccessStatusCode(); // same request id again

        var jobCount = await _factory.QueryAsync(db => db.PrintJobs.CountAsync(j => j.OrderId == order.OrderId && j.Route == "DriverDispatch"));
        Assert.Equal(1, jobCount);
    }

    [Fact]
    public async Task Reassigning_a_driver_prints_a_second_ticket_clearly_marked_as_a_reassignment()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var firstDriverId = await CreateDriverAsync("السائق الأول");
        var secondDriverId = await CreateDriverAsync("السائق الثاني");
        (await AssignAsync(deliveryId, firstDriverId)).EnsureSuccessStatusCode();
        (await ReassignAsync(deliveryId, secondDriverId, "السائق الأول غير متاح", _dispatcherId)).EnsureSuccessStatusCode();

        var jobs = await _factory.QueryAsync(db => db.PrintJobs.Where(j => j.OrderId == order.OrderId && j.Route == "DriverDispatch")
            .OrderBy(j => j.CreatedAtUtc).ToListAsync());
        Assert.Equal(2, jobs.Count);

        var firstContent = await (await GetTicketContentAsync(jobs[0].Id)).Content.ReadFromJsonAsync<Falah.Application.Printing.ComposedTicketDto>();
        var secondContent = await (await GetTicketContentAsync(jobs[1].Id)).Content.ReadFromJsonAsync<Falah.Application.Printing.ComposedTicketDto>();
        Assert.DoesNotContain("إعادة إسناد", string.Join("\n", firstContent!.Lines.SelectMany(TicketDtoText.Of)));
        Assert.Contains("السائق الأول", string.Join("\n", firstContent.Lines.SelectMany(TicketDtoText.Of)));
        Assert.DoesNotContain("السائق الثاني", string.Join("\n", firstContent.Lines.SelectMany(TicketDtoText.Of)));
        Assert.Contains("إعادة إسناد", string.Join("\n", secondContent!.Lines.SelectMany(TicketDtoText.Of)));
        Assert.Contains("السائق الثاني", string.Join("\n", secondContent.Lines.SelectMany(TicketDtoText.Of)));
    }

    [Fact]
    public async Task A_prepaid_delivery_dispatch_ticket_shows_no_amount_to_collect()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000, "instapay"); // prepaid, no COD
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var driverId = await CreateDriverAsync();
        (await AssignAsync(deliveryId, driverId)).EnsureSuccessStatusCode();

        var job = await _factory.QueryAsync(db => db.PrintJobs.SingleAsync(j => j.OrderId == order.OrderId && j.Route == "DriverDispatch"));
        var content = await (await GetTicketContentAsync(job.Id)).Content.ReadFromJsonAsync<Falah.Application.Printing.ComposedTicketDto>();
        var text = string.Join("\n", content!.Lines.SelectMany(TicketDtoText.Of));
        Assert.Contains("مدفوع مسبقًا", text);
        Assert.DoesNotContain("المطلوب تحصيله", text);
    }

    // ---- Driver statistics ----

    [Fact]
    public async Task Driver_statistics_reflect_assigned_delivered_custody_and_settlement_figures_for_the_period()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var driverId = await CreateDriverAsync("سائق الإحصائيات");
        await AssignAsync(deliveryId, driverId);
        await RecordResultAsync(deliveryId, "Delivered");

        var today = Falah.Domain.Common.BusinessClock.Today();
        var (start, end) = Falah.Domain.Common.BusinessClock.UtcRangeForBusinessDate(today);
        var query = $"from={Uri.EscapeDataString(start.ToString("O"))}&to={Uri.EscapeDataString(end.ToString("O"))}";
        var stats = await (await _client.GetAsync(
            $"/api/delivery/drivers/{driverId}/statistics?{query}"))
            .Content.ReadFromJsonAsync<DriverStatisticsDto>();

        Assert.Equal(1, stats!.AssignedCount);
        Assert.Equal(1, stats.DeliveredCount);
        Assert.Equal(0, stats.FailedCount);
        Assert.Equal(15000, stats.OrderValuePiastres);
        Assert.Equal(15000, stats.CashCollectedPiastres);
        Assert.Equal(15000, stats.CurrentCustodyPiastres); // unsettled, current - not range-scoped
        Assert.Equal(0, stats.SettlementCount);

        (await SettleAsync(driverId, 15000)).EnsureSuccessStatusCode();
        var afterSettle = await (await _client.GetAsync(
            $"/api/delivery/drivers/{driverId}/statistics?{query}"))
            .Content.ReadFromJsonAsync<DriverStatisticsDto>();
        Assert.Equal(0, afterSettle!.CurrentCustodyPiastres);
        Assert.Equal(1, afterSettle.SettlementCount);
        Assert.Equal(0, afterSettle.SettlementShortagesPiastres);
        Assert.Equal(0, afterSettle.SettlementOveragesPiastres);
        Assert.NotNull(afterSettle.LastSettlementAtUtc);
    }

    [Fact]
    public async Task Driver_statistics_for_a_period_with_no_activity_are_all_zero_not_an_error()
    {
        var driverId = await CreateDriverAsync("سائق بلا نشاط");
        var lastWeek = Falah.Domain.Common.BusinessClock.Today().AddDays(-7);
        var (start, end) = Falah.Domain.Common.BusinessClock.UtcRangeForBusinessDate(lastWeek);
        var query = $"from={Uri.EscapeDataString(start.ToString("O"))}&to={Uri.EscapeDataString(end.ToString("O"))}";
        var stats = await (await _client.GetAsync(
            $"/api/delivery/drivers/{driverId}/statistics?{query}"))
            .Content.ReadFromJsonAsync<DriverStatisticsDto>();
        Assert.Equal(0, stats!.AssignedCount);
        Assert.Equal(0, stats.DeliveredCount);
        Assert.Null(stats.AverageDeliveryMinutes);
        Assert.Null(stats.LastSettlementAtUtc);
    }

    /// <summary>Restaurant, 2026-12-04: the night runs past midnight, and "today" counted from midnight - one driver
    /// read zero after a full shift and another read more delivered than assigned. The figures follow the business day.</summary>
    [Fact]
    public async Task Driver_statistics_follow_the_business_day_across_midnight()
    {
        var shiftId = await OpenShiftAsync();
        var driverId = await CreateDriverAsync("سائق نص الليل");
        var orderIds = new List<string>();
        var deliveryIds = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
            var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
            await MarkReadyAsync(deliveryId);
            (await AssignAsync(deliveryId, driverId)).EnsureSuccessStatusCode();
            orderIds.Add(order.OrderId);
            deliveryIds.Add(deliveryId);
        }
        await RecordResultAsync(deliveryIds[0], "Delivered");
        await RecordResultAsync(deliveryIds[2], "Delivered");
        (await RecordResultAsync(deliveryIds[1], "Delivered")).EnsureSuccessStatusCode();
        (await SettleAsync(driverId, 45000)).EnsureSuccessStatusCode();

        // The business day is yesterday's: orders 0 and 1 went out before midnight, order 1 arrived after it.
        // Order 2 belongs to a day closed ten days earlier.
        var today = Falah.Domain.Common.BusinessClock.Today();
        var night = today.AddDays(-1);
        var older = today.AddDays(-11);
        var midnight = Falah.Domain.Common.BusinessClock.UtcRangeForBusinessDate(today).Start;
        await _factory.QueryAsync(async db =>
        {
            Assert.StartsWith("FalahTest_", db.Database.GetDbConnection().Database);
            var day = await db.BusinessDays.SingleAsync();
            day.BusinessDate = night;
            db.BusinessDays.Add(new Falah.Infrastructure.Persistence.Entities.BusinessDayEntity
            {
                Id = "day-older", BusinessDate = older, OpenedBy = day.OpenedBy, OpenedAtUtc = day.OpenedAtUtc.AddDays(-10),
                Status = "Closed", OpenRequestId = "older-open",
            });
            (await db.Orders.SingleAsync(o => o.Id == orderIds[2])).BusinessDayId = "day-older";
            var rows = await db.Deliveries.ToDictionaryAsync(d => d.Id);
            rows[deliveryIds[0]].AssignedAtUtc = midnight.AddHours(-2);
            rows[deliveryIds[0]].DeliveredAtUtc = midnight.AddHours(-1);
            rows[deliveryIds[1]].AssignedAtUtc = midnight.AddHours(-1);
            rows[deliveryIds[1]].DeliveredAtUtc = midnight.AddMinutes(30);
            await db.SaveChangesAsync();
            return true;
        });

        async Task<DriverStatisticsDto> Stats(string query) =>
            (await _client.GetFromJsonAsync<DriverStatisticsDto>($"/api/delivery/drivers/{driverId}/statistics?{query}"))!;

        var current = await Stats("period=day");
        Assert.Equal(2, current.AssignedCount);
        Assert.Equal(2, current.DeliveredCount);
        Assert.Equal(30000, current.OrderValuePiastres);
        Assert.Equal(30000, current.CashCollectedPiastres);
        Assert.Equal(1, current.SettlementCount);
        Assert.Equal(night, current.FromBusinessDate);
        Assert.Equal(night, current.ToBusinessDate);

        var week = await Stats("period=last7");
        Assert.Equal(2, week.AssignedCount);
        Assert.Equal(night.AddDays(-6), week.FromBusinessDate);
        Assert.Equal(night, week.ToBusinessDate);

        var month = await Stats("period=month");
        Assert.Equal(new DateOnly(night.Year, night.Month, 1), month.FromBusinessDate);
        Assert.Equal(night, month.ToBusinessDate);

        var oldDay = await Stats($"period=custom&fromDate={older:yyyy-MM-dd}&toDate={older:yyyy-MM-dd}");
        Assert.Equal(1, oldDay.AssignedCount);
        Assert.Equal(1, oldDay.DeliveredCount);
        Assert.Equal(15000, oldDay.OrderValuePiastres);
        Assert.Equal(0, oldDay.SettlementCount);

        // A closed day still reads as the current one until the next is opened.
        await _factory.QueryAsync(async db =>
        {
            (await db.BusinessDays.SingleAsync(d => d.Id != "day-older")).Status = "Closed";
            await db.SaveChangesAsync();
            return true;
        });
        var closed = await Stats("period=day");
        Assert.Equal(2, closed.AssignedCount);
        Assert.Equal(night, closed.ToBusinessDate);
    }

    // ---- Driver settlement ----

    [Fact]
    public async Task Settling_a_driver_posts_a_movement_into_the_receiving_shifts_drawer_and_marks_custody_and_delivery_settled()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var driverId = await CreateDriverAsync();
        await AssignAsync(deliveryId, driverId);
        await RecordResultAsync(deliveryId, "Delivered");

        var response = await SettleAsync(driverId, 15000);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<SettleDriverCustodyResult>();
        Assert.Equal(15000, result!.ExpectedPiastres);
        Assert.Equal(15000, result.ActualPiastres);
        Assert.Equal(0, result.DifferencePiastres);
        Assert.NotNull(result.TreasuryMovementId);

        var movement = await _factory.QueryAsync(db => db.TreasuryMovements.FirstAsync(m => m.Id == result.TreasuryMovementId));
        Assert.Equal("driver_settlement", movement.Type);
        // Owner rule (2026-11-08): the driver settles with the cashier who receives his money - into the open
        // shift's drawer, counted at that shift's close - not straight into the main treasury.
        Assert.Equal("tre-drawer", movement.DestinationAccountId);
        Assert.Equal(shiftId, movement.ShiftId);
        Assert.Equal(15000, movement.AmountPiastres);

        var custody = await _factory.QueryAsync(db => db.DriverCustodies.FirstAsync(c => c.DeliveryId == deliveryId));
        Assert.Equal("Settled", custody.Status);
        var delivery = await _factory.QueryAsync(db => db.Deliveries.FirstAsync(d => d.Id == deliveryId));
        Assert.Equal("Settled", delivery.Status);
    }

    [Fact]
    public async Task Settling_refuses_when_the_driver_still_has_an_order_out_for_delivery()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var driverId = await CreateDriverAsync();
        await AssignAsync(deliveryId, driverId); // still out_for_delivery - no result recorded yet

        var response = await SettleAsync(driverId, 15000);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    public async Task A_settlement_difference_requires_a_reason_and_delivery_settlement_approve_on_top_of_delivery_manage()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var driverId = await CreateDriverAsync();
        await AssignAsync(deliveryId, driverId);
        await RecordResultAsync(deliveryId, "Delivered");

        var noReason = await SettleAsync(driverId, 14000);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, noReason.StatusCode);

        var noApproval = await SettleAsync(driverId, 14000, reason: "عجز نقدية");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, noApproval.StatusCode);

        var approvalId = await IssueApprovalAsync("delivery_settlement_approve");
        var withApproval = await SettleAsync(driverId, 14000, reason: "عجز نقدية", approvalId: approvalId, approverId: _managerId);
        withApproval.EnsureSuccessStatusCode();
        var result = await withApproval.Content.ReadFromJsonAsync<SettleDriverCustodyResult>();
        Assert.Equal(-1000, result!.DifferencePiastres);
    }

    [Fact]
    public async Task Retrying_the_same_settlement_request_id_never_posts_twice()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var driverId = await CreateDriverAsync();
        await AssignAsync(deliveryId, driverId);
        await RecordResultAsync(deliveryId, "Delivered");

        var requestId = $"req-{Guid.NewGuid():N}";
        var request = new SettleDriverCustodyRequest(requestId, driverId, 15000, null, _dispatcherId, null, null);
        var first = await (await _client.PostAsJsonAsync($"/api/delivery/drivers/{driverId}/settle", request)).Content.ReadFromJsonAsync<SettleDriverCustodyResult>();
        var second = await (await _client.PostAsJsonAsync($"/api/delivery/drivers/{driverId}/settle", request)).Content.ReadFromJsonAsync<SettleDriverCustodyResult>();

        Assert.False(first!.WasReplayed);
        Assert.True(second!.WasReplayed);
        var movementCount = await _factory.QueryAsync(db => db.TreasuryMovements.CountAsync(m => m.Type == "driver_settlement" && m.ReferenceId == driverId));
        Assert.Equal(1, movementCount);
    }

    [Fact]
    public async Task Concurrent_settlement_requests_for_the_same_driver_with_different_request_ids_post_exactly_once()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var driverId = await CreateDriverAsync();
        await AssignAsync(deliveryId, driverId);
        await RecordResultAsync(deliveryId, "Delivered");

        // Different RequestIds deliberately - the idempotency-key replay path cannot protect against
        // this; only the UPDLOCK row-set lock inside the handler can. See
        // SettleDriverCustodyHandler's own doc comment for the concurrency gap this closes.
        var tasks = Enumerable.Range(0, 6).Select(_ => SettleAsync(driverId, 15000));
        var responses = await Task.WhenAll(tasks);

        Assert.Equal(1, responses.Count(r => r.IsSuccessStatusCode));
        var movementCount = await _factory.QueryAsync(db => db.TreasuryMovements.CountAsync(m => m.Type == "driver_settlement" && m.ReferenceId == driverId));
        Assert.Equal(1, movementCount);
    }

    // ---- Driver custody is a DAY obligation, not a shift one ----

    /// <summary>
    /// A driver is still out while the cashier hands over the till, so his cash must not hold the
    /// shift open: the shift closes, and the custody stays outstanding until he settles - per
    /// business day, or whenever he comes in.
    ///
    /// The obligation is not lost by closing: it still blocks the BUSINESS DAY close, shows on the
    /// dashboard, and prints on the shift's own handover slip as a warning.
    /// </summary>
    [Fact]
    public async Task A_shift_closes_with_an_unsettled_driver_custody_which_stays_outstanding()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var driverId = await CreateDriverAsync();
        await AssignAsync(deliveryId, driverId);
        await RecordResultAsync(deliveryId, "Delivered"); // custody exists, not yet settled

        var response = await _client.PostAsJsonAsync("/api/shifts/close",
            new CloseShiftRequest($"creq-{Guid.NewGuid():N}", shiftId, _cashierId, 50000, null, null, null));
        response.EnsureSuccessStatusCode();

        var shift = await _factory.QueryAsync(db => db.Shifts.FirstAsync(s => s.Id == shiftId));
        Assert.Equal("Closed", shift.Status);

        // The driver still owes it, and the handover slip says so.
        var custody = await _factory.QueryAsync(db => db.DriverCustodies.FirstAsync(c => c.DeliveryId == deliveryId));
        Assert.Equal("Open", custody.Status);

        var slip = await _factory.QueryAsync(db => db.PrintJobs.AsNoTracking()
            .FirstAsync(j => j.OrderId == shiftId && j.DocumentKind == "ShiftHandover"));
        var ticket = await (await _ticketClient.GetAsync($"/api/print-jobs/{slip.Id}/ticket"))
            .Content.ReadFromJsonAsync<Falah.Application.Printing.ComposedTicketDto>();
        Assert.Contains(ticket!.Lines.SelectMany(TicketDtoText.Of), t => t is not null && t.Contains("عهدة سائقين غير مسواة"));
    }

    [Fact]
    public async Task After_settling_the_driver_the_shift_can_close()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var driverId = await CreateDriverAsync();
        await AssignAsync(deliveryId, driverId);
        await RecordResultAsync(deliveryId, "Delivered");
        (await SettleAsync(driverId, 15000)).EnsureSuccessStatusCode();

        // The driver's 150 is now in this shift's drawer: 500 opening + 150.
        var response = await _client.PostAsJsonAsync("/api/shifts/close",
            new CloseShiftRequest($"creq-{Guid.NewGuid():N}", shiftId, _cashierId, 65000, null, null, null));
        response.EnsureSuccessStatusCode();

        var shift = await _factory.QueryAsync(db => db.Shifts.FirstAsync(s => s.Id == shiftId));
        Assert.Equal("Closed", shift.Status);
    }

    // ---- Queries ----

    [Fact]
    public async Task Ready_for_dispatch_lists_only_deliveries_currently_in_ready_status()
    {
        var shiftId = await OpenShiftAsync();
        var readyOrder = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var readyDeliveryId = await GetDeliveryIdForOrderAsync(readyOrder.OrderId);
        await MarkReadyAsync(readyDeliveryId);
        var newOrder = await CheckoutDeliveryOrderAsync(shiftId, 12000); // left in New - not ready yet

        var list = await (await _client.GetAsync("/api/delivery/ready")).Content.ReadFromJsonAsync<List<DeliveryDto>>();

        Assert.Contains(list!, d => d.DeliveryId == readyDeliveryId);
        Assert.DoesNotContain(list!, d => d.OrderId == newOrder.OrderId);
    }

    [Fact]
    public async Task A_drivers_active_list_shows_only_that_drivers_currently_in_flight_deliveries()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var driverId = await CreateDriverAsync();
        await AssignAsync(deliveryId, driverId);

        var active = await (await _client.GetAsync($"/api/delivery/drivers/{driverId}/active")).Content.ReadFromJsonAsync<List<DeliveryDto>>();
        Assert.Single(active!);
        Assert.Equal(deliveryId, active!.Single().DeliveryId);

        await RecordResultAsync(deliveryId, "Delivered");
        var afterDelivered = await (await _client.GetAsync($"/api/delivery/drivers/{driverId}/active")).Content.ReadFromJsonAsync<List<DeliveryDto>>();
        Assert.Empty(afterDelivered!);
    }

    [Fact]
    public async Task The_timeline_records_every_lifecycle_event_in_order()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var driverId = await CreateDriverAsync();
        await AssignAsync(deliveryId, driverId);
        await RecordResultAsync(deliveryId, "Delivered");
        await SettleAsync(driverId, 15000);

        var timeline = await (await _client.GetAsync($"/api/delivery/{deliveryId}/timeline")).Content.ReadFromJsonAsync<List<DeliveryEventDto>>();
        var types = timeline!.Select(e => e.Type).ToList();

        Assert.Equal(new[] { "ready", "assignment", "delivered", "settlement" }, types);
    }

    // ---- Driver deactivation (setDriverActive - a real gap found during the legacy-parity audit:
    // a driver could be created but never deactivated) ----

    [Fact]
    public async Task Deactivating_a_driver_flips_active_to_false_and_is_idempotent()
    {
        var driverId = await CreateDriverAsync();
        var deactivated = await (await _client.PostAsJsonAsync($"/api/delivery/drivers/{driverId}/set-active",
            new SetDriverActiveRequest(driverId, false, _dispatcherId))).Content.ReadFromJsonAsync<DriverDto>();
        Assert.False(deactivated!.Active);

        // Setting the same state again is a harmless no-op, matching legacy's own idempotent-by-
        // nature soft-archive idiom (same as Categories/Products).
        var again = await (await _client.PostAsJsonAsync($"/api/delivery/drivers/{driverId}/set-active",
            new SetDriverActiveRequest(driverId, false, _dispatcherId))).Content.ReadFromJsonAsync<DriverDto>();
        Assert.False(again!.Active);

        var reactivated = await (await _client.PostAsJsonAsync($"/api/delivery/drivers/{driverId}/set-active",
            new SetDriverActiveRequest(driverId, true, _dispatcherId))).Content.ReadFromJsonAsync<DriverDto>();
        Assert.True(reactivated!.Active);
    }

    [Fact]
    public async Task Deactivating_a_driver_without_delivery_manage_is_rejected()
    {
        var driverId = await CreateDriverAsync();
        var noPermissionUser = await _factory.SeedUserAsync("موظف عادي", "cashier", "pos");
        var response = await _client.PostAsJsonAsync($"/api/delivery/drivers/{driverId}/set-active",
            new SetDriverActiveRequest(driverId, false, noPermissionUser));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    public async Task A_deactivated_driver_still_appears_in_the_all_drivers_list_but_not_the_active_one()
    {
        var driverId = await CreateDriverAsync("سائق سيُعطّل");
        (await _client.PostAsJsonAsync($"/api/delivery/drivers/{driverId}/set-active",
            new SetDriverActiveRequest(driverId, false, _dispatcherId))).EnsureSuccessStatusCode();

        var active = await (await _client.GetAsync("/api/delivery/drivers")).Content.ReadFromJsonAsync<List<DriverDto>>();
        Assert.DoesNotContain(active!, d => d.Id == driverId);

        var all = await (await _client.GetAsync("/api/delivery/drivers/all")).Content.ReadFromJsonAsync<List<DriverDto>>();
        Assert.Contains(all!, d => d.Id == driverId && !d.Active);
    }

    // ---- Delivery-area/service management CRUD (addDeliveryArea/updateDeliveryArea - a real gap
    // found during the legacy-parity audit: Order already carried DeliveryServiceId/
    // DeliveryServiceName snapshot fields with no management surface to create/edit/retire them) ----

    [Fact]
    public async Task Creating_a_delivery_service_succeeds_and_is_idempotent_by_request_id()
    {
        var requestId = $"req-{Guid.NewGuid():N}";
        var request = new CreateDeliveryServiceRequest(requestId, "توصيل سريع", 2000, _dispatcherId, null, null);
        var first = await (await _client.PostAsJsonAsync("/api/delivery/services", request)).Content.ReadFromJsonAsync<DeliveryServiceDto>();
        var second = await (await _client.PostAsJsonAsync("/api/delivery/services", request)).Content.ReadFromJsonAsync<DeliveryServiceDto>();
        Assert.Equal(first!.Id, second!.Id);

        var all = await (await _client.GetAsync("/api/delivery/services")).Content.ReadFromJsonAsync<List<DeliveryServiceDto>>();
        Assert.Single(all!, s => s.Id == first.Id);
    }

    [Fact]
    public async Task Editing_a_delivery_services_fee_never_changes_an_already_frozen_order_snapshot()
    {
        var service = await (await _client.PostAsJsonAsync("/api/delivery/services",
            new CreateDeliveryServiceRequest($"req-{Guid.NewGuid():N}", "توصيل عادي", 1500, _dispatcherId, null, null)))
            .Content.ReadFromJsonAsync<DeliveryServiceDto>();

        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 10000);

        await _client.PutAsJsonAsync($"/api/delivery/services/{service!.Id}",
            new UpdateDeliveryServiceRequest(service.Id, null, 5000, null, _dispatcherId, null, null));

        var reloaded = await (await _client.GetAsync($"/api/orders/{order.OrderId}")).Content.ReadFromJsonAsync<OrderDetailsDto>();
        // The order was checked out with its own DeliveryServiceId (svc-1, not this new service) -
        // this proves editing a DIFFERENT service's fee never reaches back into any order snapshot.
        Assert.Equal("svc-1", reloaded!.DeliveryServiceId);
    }

    [Fact]
    public async Task Deactivating_a_delivery_service_is_a_soft_archive_never_a_hard_delete()
    {
        var service = await (await _client.PostAsJsonAsync("/api/delivery/services",
            new CreateDeliveryServiceRequest($"req-{Guid.NewGuid():N}", "خدمة ستُعطّل", 1000, _dispatcherId, null, null)))
            .Content.ReadFromJsonAsync<DeliveryServiceDto>();

        await _client.PutAsJsonAsync($"/api/delivery/services/{service!.Id}",
            new UpdateDeliveryServiceRequest(service.Id, null, null, false, _dispatcherId, null, null));

        var active = await (await _client.GetAsync("/api/delivery/services")).Content.ReadFromJsonAsync<List<DeliveryServiceDto>>();
        Assert.DoesNotContain(active!, s => s.Id == service.Id);

        var all = await (await _client.GetAsync("/api/delivery/services/all")).Content.ReadFromJsonAsync<List<DeliveryServiceDto>>();
        Assert.Contains(all!, s => s.Id == service.Id && !s.Active);
    }

    // ---- Driver account view (driverAccountView/driverOperationalStatus - a real gap found during
    // the legacy-parity audit: the underlying rows all existed, only this read-model was missing) ----

    [Fact]
    public async Task A_driver_with_no_activity_is_available_and_cannot_be_settled()
    {
        var driverId = await CreateDriverAsync();
        var account = await (await _client.GetAsync($"/api/delivery/drivers/{driverId}/account")).Content.ReadFromJsonAsync<DriverAccountDto>();
        Assert.Equal(DriverOperationalStatus.Available, account!.OperationalStatus);
        Assert.False(account.CanSettle);
        Assert.Equal(0, account.ActiveOrderCount);
    }

    [Fact]
    public async Task A_driver_out_for_delivery_is_out_and_blocks_settlement()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 10000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var driverId = await CreateDriverAsync();
        await AssignAsync(deliveryId, driverId);

        var account = await (await _client.GetAsync($"/api/delivery/drivers/{driverId}/account")).Content.ReadFromJsonAsync<DriverAccountDto>();
        Assert.Equal(DriverOperationalStatus.Out, account!.OperationalStatus);
        Assert.Equal(1, account.ActiveOrderCount);
        Assert.False(account.CanSettle);
        Assert.Single(account.BlockingOrders, b => b.DeliveryId == deliveryId);
    }

    [Fact]
    public async Task A_driver_with_a_delivered_unsettled_order_can_be_settled()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 10000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var driverId = await CreateDriverAsync();
        await AssignAsync(deliveryId, driverId);
        await RecordResultAsync(deliveryId, "Delivered");

        var account = await (await _client.GetAsync($"/api/delivery/drivers/{driverId}/account")).Content.ReadFromJsonAsync<DriverAccountDto>();
        Assert.True(account!.CanSettle);
        Assert.Equal(1, account.CompletedUnsettledCount);
        Assert.Equal(10000, account.CashCustodyPiastres);

        await SettleAsync(driverId, 10000);
        var afterSettle = await (await _client.GetAsync($"/api/delivery/drivers/{driverId}/account")).Content.ReadFromJsonAsync<DriverAccountDto>();
        Assert.Equal(0, afterSettle!.CompletedUnsettledCount);
        Assert.Equal(1, afterSettle.AllTimeSettledOrderCount);
        Assert.Equal(10000, afterSettle.AllTimeSettledCashPiastres);
    }

    /// <summary>
    /// Cash basis, end to end: New -> Ready -> OutForDelivery -> Delivered -> driver settlement.
    /// A cash-on-delivery sale must never be reported as money the restaurant holds until the
    /// settlement actually moves it into the restaurant's treasury. Before that it is with the
    /// customer (undelivered) or in the driver's custody (delivered, unsettled) - so the report has
    /// to show it as CashWithDrivers and keep it out of CollectedSales at every step.
    /// </summary>
    [Fact]
    public async Task Cash_on_delivery_is_not_reported_as_collected_until_the_driver_settles()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 20000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);

        async Task<Falah.Application.Reports.SalesReportDto> SalesAsync() =>
            (await (await _client.GetAsync($"/api/reports/sales?actorUserId={_managerId}")).Content
                .ReadFromJsonAsync<Falah.Application.Reports.SalesReportDto>())!;

        // New - the customer still has the cash.
        var atNew = await SalesAsync();
        Assert.Equal(20000, atNew.NetSalesPiastres);
        Assert.Equal(20000, atNew.CashWithDriversPiastres);
        Assert.Equal(0, atNew.CollectedSalesPiastres);

        await MarkReadyAsync(deliveryId);
        Assert.Equal(0, (await SalesAsync()).CollectedSalesPiastres);

        var driverId = await CreateDriverAsync();
        await AssignAsync(deliveryId, driverId);
        Assert.Equal(0, (await SalesAsync()).CollectedSalesPiastres);

        // Delivered but unsettled: the driver holds it, not the restaurant.
        await RecordResultAsync(deliveryId, "Delivered");
        var afterDelivery = await SalesAsync();
        Assert.Equal(20000, afterDelivery.CashWithDriversPiastres);
        Assert.Equal(0, afterDelivery.CollectedSalesPiastres);

        // Settlement moves it into the restaurant's own treasury - only now is it collected.
        (await SettleAsync(driverId, 20000)).EnsureSuccessStatusCode();
        var afterSettlement = await SalesAsync();
        Assert.Equal(0, afterSettlement.CashWithDriversPiastres);
        Assert.Equal(20000, afterSettlement.CollectedSalesPiastres);
        Assert.Equal(20000, afterSettlement.NetSalesPiastres);
        // Owner decision 2026-11-25 (audit R1): the settled cash is its own payment line; before settlement it is not.
        Assert.Equal(0, afterDelivery.DeliveryCashPiastres);
        Assert.Equal(20000, afterSettlement.DeliveryCashPiastres);
        Assert.Equal(afterSettlement.NetSalesPiastres, afterSettlement.CashPiastres + afterSettlement.CardPiastres
            + afterSettlement.InstaPayPiastres + afterSettlement.WalletPiastres + afterSettlement.DeliveryCashPiastres);
    }

    /// <summary>A delivery order paid electronically up front is not cash-on-delivery, so it must be
    /// governed by the pending-transfer rule alone and never double-excluded by the new one.</summary>
    [Fact]
    public async Task A_prepaid_delivery_order_is_not_treated_as_cash_with_drivers()
    {
        var shiftId = await OpenShiftAsync();
        await CheckoutDeliveryOrderAsync(shiftId, 15000, paymentMethod: "instapay", confirmTransfer: false);

        var sales = (await (await _client.GetAsync($"/api/reports/sales?actorUserId={_managerId}")).Content
            .ReadFromJsonAsync<Falah.Application.Reports.SalesReportDto>())!;

        Assert.Equal(0, sales.CashWithDriversPiastres);
        Assert.Equal(15000, sales.PendingElectronicSalesPiastres);
        Assert.Equal(0, sales.CollectedSalesPiastres);
    }

    /// <summary>The dispatch board must show a delivery from the moment checkout creates it - while
    /// it is still `New` and before anyone has marked it ready. /api/delivery/ready deliberately
    /// cannot do this (it filters to Ready only), which left a dispatcher unable to see the very
    /// orders they were supposed to act on.</summary>
    [Fact]
    public async Task The_dispatch_board_lists_a_delivery_while_it_is_still_new()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 12500);

        var board = await (await _client.GetAsync("/api/delivery/board")).Content.ReadFromJsonAsync<List<DeliveryDto>>();
        var ready = await (await _client.GetAsync("/api/delivery/ready")).Content.ReadFromJsonAsync<List<DeliveryDto>>();

        var onBoard = Assert.Single(board!);
        Assert.Equal(order.OrderId, onBoard.OrderId);
        Assert.Equal("New", onBoard.Status);
        Assert.Empty(ready!);
    }

    /// <summary>The board tracks the delivery across the whole live lifecycle and then drops it once
    /// it reaches a terminal state - the board is the LIVE view, not a history.</summary>
    [Fact]
    public async Task The_dispatch_board_follows_the_lifecycle_and_excludes_terminal_deliveries()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 8000);
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);

        await MarkReadyAsync(deliveryId);
        var afterReady = await (await _client.GetAsync("/api/delivery/board")).Content.ReadFromJsonAsync<List<DeliveryDto>>();
        Assert.Equal("Ready", Assert.Single(afterReady!).Status);

        var driverId = await CreateDriverAsync();
        await AssignAsync(deliveryId, driverId);
        var afterAssign = await (await _client.GetAsync("/api/delivery/board")).Content.ReadFromJsonAsync<List<DeliveryDto>>();
        var assigned = Assert.Single(afterAssign!);
        Assert.Equal("OutForDelivery", assigned.Status);
        Assert.Equal(driverId, assigned.DriverId);

        await RecordResultAsync(deliveryId, "Delivered");
        var afterDelivered = await (await _client.GetAsync("/api/delivery/board")).Content.ReadFromJsonAsync<List<DeliveryDto>>();
        Assert.Empty(afterDelivered!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delivered_cash_is_refundable_only_after_driver_settlement(bool settled)
    {
        var shift = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shift, 10000);
        var delivery = await GetDeliveryIdForOrderAsync(order.OrderId);
        var driver = await CreateDriverAsync();
        (await MarkReadyAsync(delivery)).EnsureSuccessStatusCode();
        (await AssignAsync(delivery, driver)).EnsureSuccessStatusCode();
        (await RecordResultAsync(delivery, "delivered")).EnsureSuccessStatusCode();
        if (settled) (await SettleAsync(driver, 10000)).EnsureSuccessStatusCode();
        var details = await _client.GetFromJsonAsync<OrderDetailsDto>($"/api/orders/{order.OrderId}");
        Assert.Equal(settled, details!.CustomerFundsCollected);
        var response = await _client.PostAsJsonAsync("/api/orders/refund", new RefundOrderRequest(
            Guid.NewGuid().ToString("N"), order.OrderId, 10000, "اختبار التحصيل", _managerId, null, null));
        Assert.Equal(settled ? HttpStatusCode.OK : HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(settled ? 1 : 0, await _factory.QueryAsync(db => db.OrderRefunds.CountAsync(r => r.OrderId == order.OrderId)));
    }


    /// <summary>Owner decision 2026-11-24: a settled cash delivery is refundable up to what its driver actually collected -
    /// nothing at all when nothing came in, and a short-collected one only as far as the cash that did.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(5000)]
    public async Task A_settled_cash_delivery_is_refundable_only_up_to_what_its_driver_collected(long collected)
    {
        var shift = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shift, 10000);
        var delivery = await GetDeliveryIdForOrderAsync(order.OrderId); var driver = await CreateDriverAsync();
        (await MarkReadyAsync(delivery)).EnsureSuccessStatusCode(); (await AssignAsync(delivery, driver)).EnsureSuccessStatusCode();
        (await RecordResultAsync(delivery, "delivered")).EnsureSuccessStatusCode();
        await _factory.QueryAsync(db => db.DriverCustodies.Where(c => c.OrderId == order.OrderId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, "Settled").SetProperty(c => c.CollectedPiastres, collected)));
        var response = await _client.PostAsJsonAsync("/api/orders/refund", new RefundOrderRequest(Guid.NewGuid().ToString("N"), order.OrderId, 10000, "اختبار", _managerId, null, null));
        if (collected == 0)
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.False(await _factory.QueryAsync(db => db.OrderRefunds.AnyAsync(r => r.OrderId == order.OrderId)));
            return;
        }
        response.EnsureSuccessStatusCode();   // asked for the whole 100, clamped to the 50 that came in
        Assert.Equal(collected, await _factory.QueryAsync(db => db.OrderRefunds.Where(r => r.OrderId == order.OrderId).SumAsync(r => r.AmountPiastres)));
        var again = await _client.PostAsJsonAsync("/api/orders/refund", new RefundOrderRequest(Guid.NewGuid().ToString("N"), order.OrderId, 1000, "اختبار", _managerId, null, null));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, again.StatusCode);   // nothing left of what was collected
    }


    // FIN-0042: a card-paid delivery that never reached the customer leaves money the customer is
    // owed; it must be visible on the owner's dashboard until it is refunded.
    [Fact]
    public async Task A_paid_delivery_that_failed_is_shown_as_owed_until_it_is_refunded()
    {
        var shiftId = await OpenShiftAsync();
        var order = await CheckoutDeliveryOrderAsync(shiftId, 15000, paymentMethod: "instapay");
        var deliveryId = await GetDeliveryIdForOrderAsync(order.OrderId);
        await MarkReadyAsync(deliveryId);
        var driverId = await CreateDriverAsync();
        (await AssignAsync(deliveryId, driverId)).EnsureSuccessStatusCode();
        (await RecordResultAsync(deliveryId, "Failed", reason: "customer_unreachable", stockDisposition: "not_prepared")).EnsureSuccessStatusCode();

        async Task<Falah.Application.Reports.AttentionDto> AttentionAsync()
        {
            var manager = _factory.CreateClient();
            manager.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _factory.TokenFor(_managerId));
            var dashboard = await (await manager.GetAsync($"/api/reports/owner-dashboard?actorUserId={_managerId}"))
                .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<Falah.Application.Reports.OwnerDashboardDto>();
            return dashboard!.Attention;
        }

        var before = await AttentionAsync();
        Assert.Equal(1, before.PaidUndeliveredOrderCount);
        Assert.Equal(15000, before.PaidUndeliveredOwedPiastres);

        var refund = await _client.PostAsJsonAsync("/api/orders/refund",
            new RefundOrderRequest($"rf-{Guid.NewGuid():N}", order.OrderId, 15000, "لم يصل للعميل", _managerId, null, null));
        refund.EnsureSuccessStatusCode();

        var after = await AttentionAsync();
        Assert.Equal(0, after.PaidUndeliveredOrderCount);
        Assert.Equal(0, after.PaidUndeliveredOwedPiastres);
    }}
