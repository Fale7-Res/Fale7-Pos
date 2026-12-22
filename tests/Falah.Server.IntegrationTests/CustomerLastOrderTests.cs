namespace Falah.Server.IntegrationTests;

using System.Net.Http.Json;
using Falah.Application.Customers;
using Falah.Application.Orders;
using Falah.Application.Shifts;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// Owner, 2026-12-11 («كرّر آخر أوردر»): looking a caller up by phone also says how many orders they have made, when the last
/// one was, and what was in it - so the call center can put the same order in the cart with one tap.
/// </summary>
public class CustomerLastOrderTests : IAsyncLifetime
{
    private const string Phone = "01012345678";
    private FalahApiFactory _factory = default!;
    private HttpClient _client = default!;
    private string _cashierId = default!, _shiftId = default!, _kofta = default!, _pepsi = default!;

    public async Task InitializeAsync()
    {
        _factory = new FalahApiFactory();
        _client = _factory.CreateAuthenticatedClient();
        _cashierId = await _factory.SeedUserAsync("كاشير الاختبار", "cashier", "pos", "shifts_open_own", "shifts_blind_close");
        await _factory.SeedOpenBusinessDayWithFundedMainAsync();
        await _factory.SeedDeliveryServiceAsync("svc-1", 0, "توصيل سريع");
        _kofta = await _factory.SeedProductAsync(10_000, "كفتة");
        _pepsi = await _factory.SeedProductAsync(2_000, "بيبسي");
        _shiftId = (await (await _client.PostAsJsonAsync("/api/shifts/open",
            new OpenShiftRequest($"open-{Guid.NewGuid():N}", "صباحية", _cashierId, 50_000))).Content.ReadFromJsonAsync<OpenShiftResult>())!.ShiftId;
        (await _client.PostAsJsonAsync("/api/customers/upsert",
            new UpsertCustomerRequest(Phone, "أحمد", "المعادي", "شارع 9", null, null, null, null, "svc-1", "توصيل سريع"))).EnsureSuccessStatusCode();
    }

    public Task DisposeAsync() { _factory.Dispose(); return Task.CompletedTask; }

    private async Task<CheckoutOrderResult> OrderAsync(params CheckoutItemRequest[] items)
    {
        var response = await _client.PostAsJsonAsync("/api/orders/checkout", new CheckoutOrderRequest(
            CheckoutRequestId: $"req-{Guid.NewGuid():N}", CashierId: _cashierId, ShiftId: _shiftId, OrderType: "delivery", PaymentMethod: "cash",
            Items: items, DiscountPiastres: 0, DeliveryFeePiastres: 0, CompAmountPiastres: 0, CompApprovalId: null, CompApproverUserId: null, CompReason: null,
            AmountPaidPiastres: 0, SplitPayments: null, WalletProvider: null, TableNumber: null, CustomerName: "أحمد", CustomerPhone: Phone,
            DeliveryAddress: null, DeliveryArea: "المعادي", BusinessDayId: null, DeliveryStreet: "شارع 9", DeliveryServiceId: "svc-1",
            DeliveryServiceName: "توصيل سريع", CustomerPrintRoute: "Receipt"));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CheckoutOrderResult>())!;
    }

    [Fact]
    public async Task The_lookup_carries_the_order_count_and_the_last_orders_items_with_their_notes()
    {
        await OrderAsync(new CheckoutItemRequest(_pepsi, null, 1, null, null));
        var last = await OrderAsync(new CheckoutItemRequest(_kofta, null, 2, null, "حار"), new CheckoutItemRequest(_pepsi, null, 1, null, null));

        var customer = (await _client.GetFromJsonAsync<CustomerDto>($"/api/customers/lookup?phone={Phone}"))!;

        Assert.NotNull(customer.History);
        Assert.Equal(2, customer.History!.OrderCount);
        Assert.Equal(last.OrderNumber, customer.History.LastOrderNumber);
        Assert.NotNull(customer.History.LastOrderAtUtc);
        Assert.Equal(2, customer.History.LastOrderLines.Count);
        var kofta = Assert.Single(customer.History.LastOrderLines, l => l.ProductId == _kofta);
        Assert.Equal(2, kofta.Quantity);
        Assert.Equal("حار", kofta.Notes);
        Assert.Equal("كفتة", kofta.ProductName);
    }

    [Fact]
    public async Task A_cancelled_order_is_neither_counted_nor_offered_again()
    {
        await OrderAsync(new CheckoutItemRequest(_kofta, null, 1, null, null));
        var cancelled = await OrderAsync(new CheckoutItemRequest(_pepsi, null, 3, null, null));
        await _factory.QueryAsync(async db =>
        {
            var order = await db.Orders.SingleAsync(o => o.Id == cancelled.OrderId);
            order.Status = "cancelled";
            return await db.SaveChangesAsync();
        });

        var customer = (await _client.GetFromJsonAsync<CustomerDto>($"/api/customers/lookup?phone={Phone}"))!;

        Assert.Equal(1, customer.History!.OrderCount);
        Assert.Equal(_kofta, Assert.Single(customer.History.LastOrderLines).ProductId);
    }

    [Fact]
    public async Task A_customer_who_never_ordered_has_no_last_order()
    {
        var customer = (await _client.GetFromJsonAsync<CustomerDto>($"/api/customers/lookup?phone={Phone}"))!;

        Assert.Equal(0, customer.History!.OrderCount);
        Assert.Null(customer.History.LastOrderAtUtc);
        Assert.Empty(customer.History.LastOrderLines);
    }
    // Owner, 2026-12-22: the customers page shows the customer's record, and order taking warns about orders that never
    // reached them.

    [Fact]
    public async Task The_history_carries_the_first_order_and_what_the_orders_came_to_after_refunds()
    {
        var first = await OrderAsync(new CheckoutItemRequest(_pepsi, null, 1, null, null));
        var second = await OrderAsync(new CheckoutItemRequest(_kofta, null, 2, null, null));
        var cancelled = await OrderAsync(new CheckoutItemRequest(_kofta, null, 5, null, null));
        var totals = await _factory.QueryAsync(async db =>
        {
            (await db.Orders.SingleAsync(o => o.Id == cancelled.OrderId)).Status = "cancelled";
            (await db.Orders.SingleAsync(o => o.Id == second.OrderId)).RefundAmountPiastres = 1_000;
            await db.SaveChangesAsync();
            return await db.Orders.Where(o => o.Id == first.OrderId || o.Id == second.OrderId)
                .Select(o => new { o.TotalPiastres, o.CreatedAtUtc }).ToListAsync();
        });

        var history = (await _client.GetFromJsonAsync<CustomerDto>($"/api/customers/lookup?phone={Phone}"))!.History!;

        Assert.Equal(2, history.OrderCount);
        Assert.Equal(totals.Sum(o => o.TotalPiastres) - 1_000, history.OrdersTotalPiastres);
        Assert.True(history.OrdersTotalPiastres > 0);
        Assert.Equal(totals.Min(o => o.CreatedAtUtc), history.FirstOrderAtUtc);
        Assert.Equal(0, history.UndeliveredCount);
    }

    [Fact]
    public async Task Orders_that_never_reached_the_customer_are_counted_with_the_last_reason_even_once_voided()
    {
        var refused = await OrderAsync(new CheckoutItemRequest(_pepsi, null, 1, null, null));
        var returned = await OrderAsync(new CheckoutItemRequest(_kofta, null, 1, null, null));
        await OrderAsync(new CheckoutItemRequest(_kofta, null, 1, null, null));   // still on its way: not counted
        var returnedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        await _factory.QueryAsync(async db =>
        {
            var a = await db.Deliveries.SingleAsync(d => d.OrderId == refused.OrderId);
            a.Status = "Failed"; a.FailedAtUtc = DateTimeOffset.UtcNow.AddDays(-3); a.FailureReason = "customer_refused";
            (await db.Orders.SingleAsync(o => o.Id == refused.OrderId)).Status = "cancelled";   // a failed cash order is voided
            var b = await db.Deliveries.SingleAsync(d => d.OrderId == returned.OrderId);
            b.Status = "Returned"; b.ReturnedAtUtc = returnedAt; b.ReturnReason = "الأكل وصل بارد";
            return await db.SaveChangesAsync();
        });

        var history = (await _client.GetFromJsonAsync<CustomerDto>($"/api/customers/lookup?phone={Phone}"))!.History!;

        Assert.Equal(2, history.UndeliveredCount);
        Assert.Equal(returnedAt, history.LastUndeliveredAtUtc);
        Assert.Equal("رجع: الأكل وصل بارد", history.LastUndeliveredReason);
        Assert.Equal(2, history.OrderCount);   // the voided one is not an order of theirs any more
    }

    [Fact]
    public async Task A_failure_reason_reads_in_words()
    {
        var refused = await OrderAsync(new CheckoutItemRequest(_pepsi, null, 1, null, null));
        await _factory.QueryAsync(async db =>
        {
            var d = await db.Deliveries.SingleAsync(x => x.OrderId == refused.OrderId);
            d.Status = "Failed"; d.FailedAtUtc = DateTimeOffset.UtcNow; d.FailureReason = "customer_refused";
            return await db.SaveChangesAsync();
        });

        var history = (await _client.GetFromJsonAsync<CustomerDto>($"/api/customers/lookup?phone={Phone}"))!.History!;

        Assert.Equal("العميل رفض الاستلام", history.LastUndeliveredReason);
    }
}
