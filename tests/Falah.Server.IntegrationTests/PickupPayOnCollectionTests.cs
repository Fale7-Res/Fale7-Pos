namespace Falah.Server.IntegrationTests;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Falah.Application.Approvals;
using Falah.Application.BusinessDay;
using Falah.Application.Orders;
using Falah.Application.Reports;
using Falah.Application.Shifts;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// UI-0025 (owner decision 2026-11-22): a pickup is registered and sent to the kitchen first, and the
/// customer pays when collecting it. It is a sale only once paid - at that moment and in the shift that
/// took the money. An unpaid one blocks the business-day close until it is collected or a manager
/// cancels it (nothing to refund; the food is wasted or back in stock).
/// </summary>
public class PickupPayOnCollectionTests : IAsyncLifetime
{
    private FalahApiFactory _factory = default!;
    private HttpClient _client = default!;
    private string _cashierId = default!;
    private string _managerId = default!;
    private string _productId = default!;

    public async Task InitializeAsync()
    {
        _factory = new FalahApiFactory();
        _client = _factory.CreateAuthenticatedClient();
        _cashierId = await _factory.SeedUserAsync("كاشير", "cashier", "pos", "shifts_open_own", "shifts_blind_close");
        _managerId = await _factory.SeedUserAsync("المدير", "manager", "all");
        _factory.StationUserId = _managerId;
        await _factory.FundMainAccountAsync();
        _productId = await _factory.SeedProductAsync(5000, "ساندوتش");
    }

    public Task DisposeAsync() { _factory.Dispose(); return Task.CompletedTask; }

    private async Task<string> OpenDayAsync() =>
        (await (await _client.PostAsJsonAsync("/api/business-day/open", new OpenBusinessDayRequest($"bd-{Guid.NewGuid():N}", _managerId)))
            .Content.ReadFromJsonAsync<OpenBusinessDayResult>())!.BusinessDayId;

    private async Task<string> OpenShiftAsync(long opening = 50000)
    {
        var response = await _client.PostAsJsonAsync("/api/shifts/open", new OpenShiftRequest($"open-{Guid.NewGuid():N}", "صباحية", _cashierId, opening));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<OpenShiftResult>())!.ShiftId;
    }

    private async Task CloseShiftAsync(string shiftId, long counted)
    {
        var response = await _client.PostAsJsonAsync("/api/shifts/close", new CloseShiftRequest($"creq-{Guid.NewGuid():N}", shiftId, _cashierId, counted, null, null, null));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    // prepare-close records the count it is given as the shift's first blind count, so a shift that is
    // closed afterwards is prepared with the count it will be closed with.
    private async Task<long> ExpectedCashAsync(string shiftId, long counted = 0) =>
        (await (await _client.PostAsJsonAsync("/api/shifts/prepare-close", new PrepareShiftCloseRequest(shiftId, counted)))
            .Content.ReadFromJsonAsync<PrepareShiftCloseResult>())!.ExpectedCashPiastres;

    private Task<HttpResponseMessage> RegisterAsync(string shiftId, string orderType = "pickup") =>
        _client.PostAsJsonAsync("/api/orders/checkout", new CheckoutOrderRequest(
            CheckoutRequestId: $"req-{Guid.NewGuid():N}", CashierId: _cashierId, ShiftId: shiftId,
            OrderType: orderType, PaymentMethod: "cash",
            Items: new[] { new CheckoutItemRequest(_productId, null, 1, null, null) },
            DiscountPiastres: 0, DeliveryFeePiastres: 0, CompAmountPiastres: 0,
            CompApprovalId: null, CompApproverUserId: null, CompReason: null,
            AmountPaidPiastres: 0, SplitPayments: null, WalletProvider: null,
            TableNumber: null, CustomerName: "أحمد", CustomerPhone: "01012345678", DeliveryAddress: null, DeliveryArea: null, BusinessDayId: null,
            PayOnCollection: true));

    private async Task<CheckoutOrderResult> RegisterOkAsync(string shiftId)
    {
        var response = await RegisterAsync(shiftId);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CheckoutOrderResult>())!;
    }

    private Task<HttpResponseMessage> CollectAsync(string orderId, string shiftId, string method, long paid, string? requestId = null) =>
        _client.PostAsJsonAsync("/api/orders/collect-pickup",
            new CollectPickupPaymentRequest(requestId ?? $"col-{Guid.NewGuid():N}", orderId, _cashierId, shiftId, method, paid));

    private async Task<SalesReportDto> SalesTodayAsync()
    {
        var today = Falah.Domain.Common.BusinessClock.Today().ToString("yyyy-MM-dd");
        return (await _client.GetFromJsonAsync<SalesReportDto>($"/api/reports/sales?actorUserId={_managerId}&from={today}&to={today}"))!;
    }

    private async Task CompleteClosingChecklistAsync(string dayId)
    {
        foreach (var itemId in new[] { "close-shifts", "close-drawer", "close-delivery" })
            (await _client.PostAsJsonAsync($"/api/business-day/{dayId}/checklist/{itemId}",
                new CompleteChecklistItemRequest(dayId, itemId, true, _managerId))).EnsureSuccessStatusCode();
    }

    private Task<HttpResponseMessage> CloseDayAsync(string dayId) =>
        _client.PostAsJsonAsync($"/api/business-day/{dayId}/close", new CloseBusinessDayRequest($"close-{Guid.NewGuid():N}", dayId, _managerId, null, null));

    [Fact]
    public async Task A_registered_pickup_is_no_sale_until_its_customer_pays_on_collection()
    {
        await OpenDayAsync();
        var shiftId = await OpenShiftAsync();
        var registered = await RegisterOkAsync(shiftId);

        Assert.False(registered.IsPaid);
        Assert.True(registered.AwaitingCollection);
        Assert.Equal(5000, registered.TotalPiastres);
        var before = await SalesTodayAsync();
        Assert.Equal(0, before.OrderCount);
        Assert.Equal(0, before.NetSalesPiastres);
        Assert.Equal(50000, await ExpectedCashAsync(shiftId));
        var waiting = await _client.GetFromJsonAsync<List<AwaitingPickupDto>>("/api/orders/awaiting-collection");
        Assert.Equal(registered.OrderId, Assert.Single(waiting!).OrderId);

        var collected = await CollectAsync(registered.OrderId, shiftId, "cash", 6000);
        collected.EnsureSuccessStatusCode();
        var paid = (await collected.Content.ReadFromJsonAsync<CheckoutOrderResult>())!;
        Assert.True(paid.IsPaid);
        Assert.Equal(1000, paid.ChangeDuePiastres);

        var after = await SalesTodayAsync();
        Assert.Equal(1, after.OrderCount);
        Assert.Equal(5000, after.NetSalesPiastres);
        Assert.Equal(5000, after.CashPiastres);
        Assert.Equal(55000, await ExpectedCashAsync(shiftId));
        Assert.Empty((await _client.GetFromJsonAsync<List<AwaitingPickupDto>>("/api/orders/awaiting-collection"))!);
    }

    [Fact]
    public async Task Collected_in_a_later_shift_the_sale_and_the_cash_belong_to_that_shift()
    {
        await OpenDayAsync();
        var first = await OpenShiftAsync();
        var registered = await RegisterOkAsync(first);
        Assert.Equal(50000, await ExpectedCashAsync(first, counted: 50000));
        await CloseShiftAsync(first, 50000);

        var second = await OpenShiftAsync();
        (await CollectAsync(registered.OrderId, second, "cash", 5000)).EnsureSuccessStatusCode();

        Assert.Equal(55000, await ExpectedCashAsync(second));
        var order = await _factory.QueryAsync(db => db.Orders.AsNoTracking().SingleAsync(o => o.Id == registered.OrderId));
        Assert.Equal(second, order.ShiftId);
        Assert.Equal(first, order.RegisteredShiftId);
        var movementShift = await _factory.QueryAsync(db => db.TreasuryMovements.AsNoTracking()
            .Where(m => m.ReferenceId == registered.OrderId && m.Type == "sale_collection").Select(m => m.ShiftId).SingleAsync());
        Assert.Equal(second, movementShift);
    }

    [Fact]
    public async Task A_paid_pickup_amendment_is_counted_once_and_its_increase_belongs_to_the_collection_shift()
    {
        await OpenDayAsync();
        var first = await OpenShiftAsync();
        var checkout = new CheckoutOrderRequest(
            CheckoutRequestId: $"paid-{Guid.NewGuid():N}", CashierId: _cashierId, ShiftId: first,
            OrderType: "pickup", PaymentMethod: "cash",
            Items: new[] { new CheckoutItemRequest(_productId, null, 1, null, null) },
            DiscountPiastres: 0, DeliveryFeePiastres: 0, CompAmountPiastres: 0,
            CompApprovalId: null, CompApproverUserId: null, CompReason: null,
            AmountPaidPiastres: 5000, SplitPayments: null, WalletProvider: null,
            TableNumber: null, CustomerName: "أحمد", CustomerPhone: "01012345678", DeliveryAddress: null, DeliveryArea: null,
            BusinessDayId: null, PayOnCollection: false);
        var paidResponse = await _client.PostAsJsonAsync("/api/orders/checkout", checkout);
        paidResponse.EnsureSuccessStatusCode();
        var paid = (await paidResponse.Content.ReadFromJsonAsync<CheckoutOrderResult>())!;
        Assert.Equal(55000, await ExpectedCashAsync(first, counted: 55000));
        await CloseShiftAsync(first, 55000);

        var second = await OpenShiftAsync(opening: 1000);
        var amendment = new AmendDeliveryOrderRequest(
            $"amend-{Guid.NewGuid():N}", paid.OrderId,
            new[] { new CheckoutItemRequest(_productId, null, 2, null, null) }, _managerId);
        var amended = await _factory.PostAsSessionOfAsync(_client, _managerId, "/api/orders/amend-delivery", amendment);
        amended.EnsureSuccessStatusCode();
        Assert.Equal(10000, (await amended.Content.ReadFromJsonAsync<AmendDeliveryOrderResult>())!.TotalPiastres);

        (await CollectAsync(paid.OrderId, second, "cash", 5000)).EnsureSuccessStatusCode();
        var closedFirstExpected = await _factory.QueryAsync(db => db.Shifts.AsNoTracking()
            .Where(s => s.Id == first).Select(s => s.ExpectedCashPiastres).SingleAsync());
        Assert.Equal(55000, closedFirstExpected);
        Assert.Equal(6000, await ExpectedCashAsync(second));

        var firstSales = await _client.GetFromJsonAsync<SalesReportDto>(
            $"/api/reports/sales?actorUserId={_managerId}&shiftId={first}");
        var secondSales = await _client.GetFromJsonAsync<SalesReportDto>(
            $"/api/reports/sales?actorUserId={_managerId}&shiftId={second}");
        var todaySales = await SalesTodayAsync();
        Assert.Equal(5000, firstSales!.NetSalesPiastres);
        Assert.Equal(5000, firstSales.CashPiastres);
        Assert.Equal(5000, secondSales!.NetSalesPiastres);
        Assert.Equal(5000, secondSales.CashPiastres);
        Assert.Equal(10000, todaySales.NetSalesPiastres);
        Assert.Equal(10000, todaySales.CashPiastres);
        Assert.Equal(1, todaySales.OrderCount);
    }

    [Fact]
    public async Task A_repeated_collection_replays_and_a_second_collection_is_refused()
    {
        await OpenDayAsync();
        var shiftId = await OpenShiftAsync();
        var registered = await RegisterOkAsync(shiftId);

        (await CollectAsync(registered.OrderId, shiftId, "card", 5000, requestId: "col-same")).EnsureSuccessStatusCode();
        var replay = (await (await CollectAsync(registered.OrderId, shiftId, "card", 5000, requestId: "col-same")).Content.ReadFromJsonAsync<CheckoutOrderResult>())!;
        Assert.True(replay.WasReplayed);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await CollectAsync(registered.OrderId, shiftId, "cash", 5000)).StatusCode);

        var movements = await _factory.QueryAsync(db => db.TreasuryMovements.AsNoTracking()
            .CountAsync(m => m.ReferenceId == registered.OrderId && m.Type == "sale_collection"));
        Assert.Equal(1, movements);
        Assert.Equal(5000, (await SalesTodayAsync()).CardPiastres);
    }

    [Fact]
    public async Task An_unpaid_pickup_blocks_the_day_close_until_a_manager_cancels_it()
    {
        var dayId = await OpenDayAsync();
        var shiftId = await OpenShiftAsync();
        var registered = await RegisterOkAsync(shiftId);
        await CloseShiftAsync(shiftId, 50000);
        await CompleteClosingChecklistAsync(dayId);

        var blocked = await CloseDayAsync(dayId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, blocked.StatusCode);
        Assert.Contains("UNCOLLECTED_PICKUP", await blocked.Content.ReadAsStringAsync());

        // Owner, 2026-11-24: a manager is needed once the kitchen has its paper (before it, no admin code at all).
        await _factory.QueryAsync(db => db.PrintJobs.Where(j => j.OrderId == registered.OrderId).ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, "Succeeded")));
        // The cashier alone cannot cancel it.
        var refused = await _client.PostAsJsonAsync("/api/orders/cancel-uncollected-pickup",
            new CancelUncollectedPickupRequest($"cx-{Guid.NewGuid():N}", registered.OrderId, "العميل ما جاش", "not_prepared", _cashierId, null, null));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);

        var approvalId = (await (await _factory.PostAsSessionOfAsync(_client, _cashierId, "/api/approvals/issue",
            new IssueManagerApprovalRequest(_factory.PinFor(_managerId), "pickup_cancel", "العميل ما جاش"))).Content.ReadFromJsonAsync<IssueManagerApprovalResult>())!.ApprovalId;
        (await _client.PostAsJsonAsync("/api/orders/cancel-uncollected-pickup",
            new CancelUncollectedPickupRequest($"cx-{Guid.NewGuid():N}", registered.OrderId, "العميل ما جاش", "not_prepared", _cashierId, approvalId, _managerId)))
            .EnsureSuccessStatusCode();

        (await CloseDayAsync(dayId)).EnsureSuccessStatusCode();
        Assert.Equal(0, (await SalesTodayAsync()).NetSalesPiastres);
        var noMoney = await _factory.QueryAsync(db => db.TreasuryMovements.AsNoTracking().CountAsync(m => m.ReferenceId == registered.OrderId));
        Assert.Equal(0, noMoney);
    }

    // Owner, 2026-11-23 (2026-11-24: once its kitchen paper printed): cancelling an unpaid pickup takes a manager's PIN - a cashier's own
    // permissions (even orders_refund) are not enough. A manager logged in at the till is the manager.
    [Fact]
    public async Task A_cashier_cannot_cancel_an_unpaid_pickup_without_a_managers_pin_whatever_they_hold()
    {
        var trusted = await _factory.SeedUserAsync("كاشير قديم", "cashier", "pos", "orders_refund", "shifts_open_own");
        await OpenDayAsync();
        var shiftId = await OpenShiftAsync();
        var registered = await RegisterOkAsync(shiftId);
        // Owner, 2026-11-24: a manager is needed once the kitchen has its paper (before it, no admin code at all).
        await _factory.QueryAsync(db => db.PrintJobs.Where(j => j.OrderId == registered.OrderId).ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, "Succeeded")));

        var refused = await _client.PostAsJsonAsync("/api/orders/cancel-uncollected-pickup",
            new CancelUncollectedPickupRequest($"cx-{Guid.NewGuid():N}", registered.OrderId, "العميل ما جاش", "prepared", trusted, null, null));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);

        (await _client.PostAsJsonAsync("/api/orders/cancel-uncollected-pickup",
            new CancelUncollectedPickupRequest($"cx-{Guid.NewGuid():N}", registered.OrderId, "العميل ما جاش", "prepared", _managerId, null, null)))
            .EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Only_a_pickup_can_be_paid_on_collection()
    {
        await OpenDayAsync();
        var shiftId = await OpenShiftAsync();
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await RegisterAsync(shiftId, orderType: "takeaway")).StatusCode);
    }

    private async Task<CheckoutOrderResult> PaidPickupAsync(string shiftId, long paidPiastres = 5000)
    {
        var response = await _client.PostAsJsonAsync("/api/orders/checkout", new CheckoutOrderRequest(
            CheckoutRequestId: $"paid-{Guid.NewGuid():N}", CashierId: _cashierId, ShiftId: shiftId,
            OrderType: "pickup", PaymentMethod: "cash",
            Items: new[] { new CheckoutItemRequest(_productId, null, 1, null, null) },
            DiscountPiastres: 0, DeliveryFeePiastres: 0, CompAmountPiastres: 0,
            CompApprovalId: null, CompApproverUserId: null, CompReason: null,
            AmountPaidPiastres: paidPiastres, SplitPayments: null, WalletProvider: null,
            TableNumber: null, CustomerName: "أحمد", CustomerPhone: "01012345678", DeliveryAddress: null, DeliveryArea: null,
            BusinessDayId: null, PayOnCollection: false));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CheckoutOrderResult>())!;
    }

    private Task<HttpResponseMessage> AmendPickupAsync(string orderId, string productId, int quantity) =>
        _factory.PostAsSessionOfAsync(_client, _managerId, "/api/orders/amend-delivery", new AmendDeliveryOrderRequest(
            $"amend-{Guid.NewGuid():N}", orderId, new[] { new CheckoutItemRequest(productId, null, quantity, null, null) }, _managerId));

    // Owner, 2026-12-02: «أوردرات الاستلام أعدّل وأحذف فيها» - an unpaid pickup is edited before its customer pays (same number, the total follows the
    // edit, still waiting for its payment) and the customer then pays the edited total.
    [Fact]
    public async Task An_unpaid_pickup_can_be_edited_before_its_customer_pays_and_pays_the_edited_total()
    {
        await OpenDayAsync();
        var shiftId = await OpenShiftAsync();
        var registered = await RegisterOkAsync(shiftId);                                        // 5000, awaiting payment

        (await AmendPickupAsync(registered.OrderId, _productId, 3)).EnsureSuccessStatusCode();

        var edited = await _factory.QueryAsync(db => db.Orders.AsNoTracking().SingleAsync(o => o.Id == registered.OrderId));
        Assert.Equal(registered.OrderNumber, edited.OrderNumber);
        Assert.Equal(15000, edited.TotalPiastres);
        Assert.True(edited.AwaitingCollection);
        Assert.False(edited.IsPaid);
        Assert.Equal(0, await SalesTodayAsync().ContinueWith(t => t.Result.NetSalesPiastres));   // still no sale

        (await CollectAsync(registered.OrderId, shiftId, "cash", 15000)).EnsureSuccessStatusCode();
        Assert.Equal(15000, (await SalesTodayAsync()).NetSalesPiastres);
    }

    // Review 2026-12-02: after the first edit upwards the order is no longer IsPaid (it awaits the balance), and the second
    // edit skipped every prepaid guard because it asked IsPaid instead of "has the customer paid anything".
    [Fact]
    public async Task A_prepaid_pickup_edited_upwards_cannot_then_be_edited_below_what_the_customer_paid()
    {
        await OpenDayAsync();
        var shiftId = await OpenShiftAsync();
        var paid = await PaidPickupAsync(shiftId);                                              // 5000 paid
        (await AmendPickupAsync(paid.OrderId, _productId, 2)).EnsureSuccessStatusCode();        // 10000, 5000 left to collect
        var cheap = await _factory.SeedProductAsync(2000, "بيبسي");

        var lowered = await AmendPickupAsync(paid.OrderId, cheap, 1);                           // 2000 < 5000 already paid

        Assert.Equal(HttpStatusCode.UnprocessableEntity, lowered.StatusCode);
        Assert.Contains("تخفيض", await lowered.Content.ReadAsStringAsync());
        var order = await _factory.QueryAsync(db => db.Orders.AsNoTracking().SingleAsync(o => o.Id == paid.OrderId));
        Assert.Equal(10000, order.TotalPiastres);
        Assert.True(order.AwaitingCollection);
    }

    [Fact]
    public async Task A_prepaid_pickup_edited_back_to_what_was_paid_is_settled_and_no_longer_awaits_collection()
    {
        await OpenDayAsync();
        var shiftId = await OpenShiftAsync();
        var paid = await PaidPickupAsync(shiftId);                                              // 5000 paid
        (await AmendPickupAsync(paid.OrderId, _productId, 2)).EnsureSuccessStatusCode();        // 10000, awaiting 5000

        (await AmendPickupAsync(paid.OrderId, _productId, 1)).EnsureSuccessStatusCode();        // back to 5000 = paid

        var order = await _factory.QueryAsync(db => db.Orders.AsNoTracking().SingleAsync(o => o.Id == paid.OrderId));
        Assert.Equal(5000, order.TotalPiastres);
        Assert.True(order.IsPaid);
        Assert.False(order.AwaitingCollection);
        Assert.Empty((await _client.GetFromJsonAsync<List<AwaitingPickupDto>>("/api/orders/awaiting-collection"))!);
    }

    // ---- Review 2026-12-02 (items 4 and 5): one paid pickup edited upwards is 5000 sold when it was paid and 5000 more when the
    // balance is collected - in EVERY report, not just the sales one. These push the collection past Cairo midnight (the
    // audit record is what the date-based reports read) to prove each report reads the same two figures.

    private async Task<(string DayId, string ShiftId, string OrderId)> PaidPickupEditedAsync()
    {
        var dayId = await OpenDayAsync();
        var shiftId = await OpenShiftAsync();
        var paid = await PaidPickupAsync(shiftId);                                              // 5000 paid, sold now
        (await AmendPickupAsync(paid.OrderId, _productId, 2)).EnsureSuccessStatusCode();        // 10000: 5000 left to collect
        return (dayId, shiftId, paid.OrderId);
    }

    private async Task CollectBalanceAfterMidnightAsync(string orderId, string shiftId)
    {
        (await CollectAsync(orderId, shiftId, "cash", 5000)).EnsureSuccessStatusCode();
        await _factory.QueryAsync(async db =>
        {
            foreach (var audit in await db.AuditEvents.Where(a => a.Id.StartsWith("audit-paid-pickup-collection-") && a.ReferenceId == orderId).ToListAsync())
                audit.TimestampUtc = audit.TimestampUtc.AddDays(1);
            return await db.SaveChangesAsync();
        });
    }

    private async Task<Falah.Application.Reports.OwnerDashboardDto> DashboardAsync(DateOnly date) =>
        (await _client.GetFromJsonAsync<Falah.Application.Reports.OwnerDashboardDto>(
            $"/api/reports/owner-dashboard?actorUserId={_managerId}&businessDate={date:yyyy-MM-dd}"))!;

    private async Task<Falah.Application.Reports.SalesBridgeDto> BridgeAsync(DateOnly date) =>
        (await _client.GetFromJsonAsync<Falah.Application.Reports.OwnerFinancialReportDto>(
            $"/api/reports/owner-financial?actorUserId={_managerId}&businessDate={date:yyyy-MM-dd}"))!.SalesBridge;

    [Fact]
    public async Task A_prepaid_pickup_waiting_for_its_balance_stays_in_the_sales_of_the_shift_that_sold_it()
    {
        var (_, shiftId, _) = await PaidPickupEditedAsync();

        var shiftSales = await _client.GetFromJsonAsync<SalesReportDto>($"/api/reports/sales?actorUserId={_managerId}&shiftId={shiftId}");
        var today = await SalesTodayAsync();

        Assert.Equal(1, shiftSales!.OrderCount);
        Assert.Equal(5000, shiftSales.NetSalesPiastres);
        Assert.Equal(1, today.OrderCount);
        Assert.Equal(5000, today.NetSalesPiastres);
    }

    [Fact]
    public async Task The_business_day_report_counts_a_balance_collected_in_that_day_after_midnight()
    {
        var (dayId, shiftId, orderId) = await PaidPickupEditedAsync();
        await CollectBalanceAfterMidnightAsync(orderId, shiftId);

        var day = await _client.GetFromJsonAsync<BusinessDayReconciliationDto>($"/api/reports/business-day/{dayId}?actorUserId={_managerId}");
        var shift = await _client.GetFromJsonAsync<SalesReportDto>($"/api/reports/sales?actorUserId={_managerId}&shiftId={shiftId}");

        Assert.Equal(10000, shift!.NetSalesPiastres);
        Assert.Equal(10000, day!.Sales.NetSalesPiastres);          // the day's shifts and its report say the same
        Assert.Equal(10000, day.Sales.CashPiastres);
    }

    [Fact]
    public async Task The_owner_dashboard_trend_adds_up_to_its_headline_when_the_balance_is_collected_on_another_date()
    {
        var (_, shiftId, orderId) = await PaidPickupEditedAsync();
        await CollectBalanceAfterMidnightAsync(orderId, shiftId);
        var today = Falah.Domain.Common.BusinessClock.Today();

        var first = await DashboardAsync(today);
        var second = await DashboardAsync(today.AddDays(1));

        Assert.Equal(5000, first.Cash.NetSalesPiastres);
        Assert.Equal(5000, first.Trend.Series.Sum(p => p.NetSalesPiastres));
        Assert.Equal(5000, second.Cash.NetSalesPiastres);
        Assert.Equal(5000, second.Trend.Series.Sum(p => p.NetSalesPiastres));
    }

    [Fact]
    public async Task The_sales_bridge_follows_the_original_sale_and_the_balance_on_their_own_dates_and_leaves_no_residual()
    {
        var (_, shiftId, orderId) = await PaidPickupEditedAsync();
        var today = Falah.Domain.Common.BusinessClock.Today();

        var waiting = await BridgeAsync(today);                    // 5000 sold and received; 5000 still to collect
        Assert.Equal(5000, waiting.GrossSalesPiastres);
        Assert.Equal(5000, waiting.ReceivedThroughTreasuryPiastres);
        Assert.Equal(0, waiting.ResidualPiastres);

        await CollectBalanceAfterMidnightAsync(orderId, shiftId);
        var first = await BridgeAsync(today);
        var second = await BridgeAsync(today.AddDays(1));

        Assert.Equal(5000, first.GrossSalesPiastres);
        Assert.Equal(5000, first.ReceivedThroughTreasuryPiastres);
        Assert.Equal(0, first.ResidualPiastres);
        Assert.Equal(5000, second.GrossSalesPiastres);
        Assert.Equal(5000, second.ReceivedThroughTreasuryPiastres);
        Assert.Equal(0, second.ResidualPiastres);
    }

    // Close-out audit 2026-12-02: one busy shift, then every report that speaks of sales or cash must say the same figures - the shift's
    // sales, the day's, the calendar day's, the owner dashboard (headline and curve), the sales bridge, the drawer the close expects.
    [Fact]
    public async Task One_busy_shift_gives_the_same_sales_and_cash_in_every_report()
    {
        var dayId = await OpenDayAsync();
        var shiftId = await OpenShiftAsync(opening: 50_000);
        // 1. a takeaway sold for cash (5000)
        (await _client.PostAsJsonAsync("/api/orders/checkout", new CheckoutOrderRequest(
            CheckoutRequestId: $"tk-{Guid.NewGuid():N}", CashierId: _cashierId, ShiftId: shiftId, OrderType: "takeaway", PaymentMethod: "cash",
            Items: new[] { new CheckoutItemRequest(_productId, null, 1, null, null) },
            DiscountPiastres: 0, DeliveryFeePiastres: 0, CompAmountPiastres: 0, CompApprovalId: null, CompApproverUserId: null, CompReason: null,
            AmountPaidPiastres: 5000, SplitPayments: null, WalletProvider: null, TableNumber: null, CustomerName: null, CustomerPhone: null,
            DeliveryAddress: null, DeliveryArea: null, BusinessDayId: null))).EnsureSuccessStatusCode();
        // 2. a pickup paid in cash (5000), edited to 10000, its balance collected in cash
        var paid = await PaidPickupAsync(shiftId);
        (await AmendPickupAsync(paid.OrderId, _productId, 2)).EnsureSuccessStatusCode();
        (await CollectAsync(paid.OrderId, shiftId, "cash", 5000)).EnsureSuccessStatusCode();
        // 3. a pickup registered unpaid (5000), collected by card
        var unpaid = await RegisterOkAsync(shiftId);
        (await CollectAsync(unpaid.OrderId, shiftId, "card", 5000)).EnsureSuccessStatusCode();

        const long netSales = 5000 + 10000 + 5000;           // 20,000
        const long cash = 5000 + 10000;                       // the card sale is not in the drawer
        var today = Falah.Domain.Common.BusinessClock.Today();
        var shift = await _client.GetFromJsonAsync<SalesReportDto>($"/api/reports/sales?actorUserId={_managerId}&shiftId={shiftId}");
        var calendar = await SalesTodayAsync();
        var day = await _client.GetFromJsonAsync<BusinessDayReconciliationDto>($"/api/reports/business-day/{dayId}?actorUserId={_managerId}");
        var dashboard = await DashboardAsync(today);
        var bridge = await BridgeAsync(today);

        Assert.Equal(netSales, shift!.NetSalesPiastres);
        Assert.Equal(cash, shift.CashPiastres);
        Assert.Equal(5000, shift.CardPiastres);
        Assert.Equal(3, shift.OrderCount);
        Assert.Equal(netSales / 3, shift.AverageOrderValuePiastres);   // the average follows the balance added to the sale
        Assert.Equal(netSales, calendar.NetSalesPiastres);
        Assert.Equal(netSales, day!.Sales.NetSalesPiastres);
        Assert.Equal(cash, day.Sales.CashPiastres);
        Assert.Equal(netSales, dashboard.Cash.NetSalesPiastres);
        Assert.Equal(netSales, dashboard.Trend.Series.Sum(p => p.NetSalesPiastres));
        Assert.Equal(netSales, bridge.GrossSalesPiastres);
        Assert.Equal(0, bridge.ResidualPiastres);
        // the drawer the close expects: the float + the cash taken (the card is not in it)
        Assert.Equal(50_000 + cash, await ExpectedCashAsync(shiftId));
    }

    // Audit 2026-12-02: a prepaid pickup edited upwards keeps the day open (its balance is owed), but the blocker said «لسه ما اتدفعش» - wrong for an
    // order the customer already paid part of - and pointed at a cancel that is refused for a paid order.
    [Fact]
    public async Task A_prepaid_pickup_edited_upwards_blocks_the_day_with_what_was_paid_and_what_is_left()
    {
        var (dayId, _, orderId) = await PaidPickupEditedAsync();                                  // 5000 paid, total now 10000
        var number = await _factory.QueryAsync(db => db.Orders.AsNoTracking().Where(o => o.Id == orderId).Select(o => o.OrderNumber).SingleAsync());

        var blockers = await _client.GetFromJsonAsync<List<CloseBlockerDto>>($"/api/business-day/{dayId}/close-blockers");

        var pickup = Assert.Single(blockers!, b => b.Code == "UNCOLLECTED_PICKUP");
        Assert.Contains(number, pickup.Message);
        Assert.Contains("50", pickup.Message);                                                    // paid 50 ج and 50 ج left
        Assert.DoesNotContain("لسه ما اتدفعش", pickup.Message);
        Assert.DoesNotContain("يلغيه", pickup.Message);
    }

    // Audit 2026-12-02: the item reports left a paid pickup out while its balance waited, though its sale was already in the sales report - the
    // top items showed nothing for an order the sales had counted.
    [Fact]
    public async Task A_prepaid_pickup_waiting_for_its_balance_is_in_the_top_items()
    {
        await PaidPickupEditedAsync();                                                            // 5000 paid, edited to two, 5000 to collect
        var today = Falah.Domain.Common.BusinessClock.Today().ToString("yyyy-MM-dd");

        var items = await _client.GetFromJsonAsync<List<TopSellingItemDto>>($"/api/reports/top-items?actorUserId={_managerId}&from={today}&to={today}");

        var sandwich = Assert.Single(items!, i => i.ProductName == "ساندوتش");
        Assert.Equal(2, sandwich.Quantity);
    }

    // Review 2026-12-02: the "uncollected pickup" cancel assumes nothing was paid; an edited prepaid pickup also awaits
    // collection but holds the customer's money - cancelling it would leave that cash in the drawer with no refund.
    [Fact]
    public async Task A_prepaid_pickup_waiting_for_the_balance_cannot_be_cancelled_as_uncollected()
    {
        await OpenDayAsync();
        var shiftId = await OpenShiftAsync();
        var paid = await PaidPickupAsync(shiftId);
        (await AmendPickupAsync(paid.OrderId, _productId, 2)).EnsureSuccessStatusCode();

        var cancel = await _client.PostAsJsonAsync("/api/orders/cancel-uncollected-pickup",
            new CancelUncollectedPickupRequest($"cx-{Guid.NewGuid():N}", paid.OrderId, "العميل ما جاش", "not_prepared", _managerId, null, null));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, cancel.StatusCode);
        Assert.Contains("اتدفع", await cancel.Content.ReadAsStringAsync());
        var order = await _factory.QueryAsync(db => db.Orders.AsNoTracking().SingleAsync(o => o.Id == paid.OrderId));
        Assert.NotEqual("cancelled", order.Status);
        Assert.True(order.AwaitingCollection);
    }
}
