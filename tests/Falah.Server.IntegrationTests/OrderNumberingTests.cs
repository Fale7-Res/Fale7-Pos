namespace Falah.Server.IntegrationTests;

using System.Net.Http.Json;
using Falah.Application.Orders;
using Falah.Application.Shifts;
using Falah.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// Owner, restaurant trial 2026-11-27: the number a customer, the kitchen and the driver read restarts with every shift
/// for takeaway (#1, #2 ...), while delivery orders keep their own count for the whole business day (د1, د2 ...) and
/// restart with the next day. The order's internal sequence stays unique for everything that needs one.
/// </summary>
public class OrderNumberingTests : IAsyncLifetime
{
    private FalahApiFactory _factory = default!;
    private HttpClient _client = default!;
    private string _cashierId = default!;

    public async Task InitializeAsync()
    {
        _factory = new FalahApiFactory();
        _client = _factory.CreateAuthenticatedClient();
        _cashierId = await _factory.SeedUserAsync("كاشير الاختبار", "cashier", "pos", "shifts_open_own", "shifts_blind_close");
        await _factory.SeedOpenBusinessDayWithFundedMainAsync();
        await _factory.SeedDeliveryServiceAsync("svc-1", 0, "توصيل سريع");
    }

    public Task DisposeAsync() { _factory.Dispose(); return Task.CompletedTask; }

    private async Task<string> OpenShiftAsync() =>
        (await (await _client.PostAsJsonAsync("/api/shifts/open",
            new OpenShiftRequest($"open-{Guid.NewGuid():N}", "صباحية", _cashierId, 50_000))).Content.ReadFromJsonAsync<OpenShiftResult>())!.ShiftId;

    private async Task CloseShiftAsync(string shiftId, long countedPiastres) =>
        (await _client.PostAsJsonAsync("/api/shifts/close",
            new CloseShiftRequest($"close-{Guid.NewGuid():N}", shiftId, _cashierId, countedPiastres, null, null, null))).EnsureSuccessStatusCode();

    private async Task<CheckoutOrderResult> SellAsync(string shiftId, string orderType = "takeaway", long price = 10_000)
    {
        var productId = await _factory.SeedProductAsync(price);
        var delivery = orderType == "delivery";
        var response = await _client.PostAsJsonAsync("/api/orders/checkout", new CheckoutOrderRequest(
            CheckoutRequestId: $"req-{Guid.NewGuid():N}", CashierId: _cashierId, ShiftId: shiftId, OrderType: orderType, PaymentMethod: "cash",
            Items: new[] { new CheckoutItemRequest(productId, null, 1, null, null) },
            DiscountPiastres: 0, DeliveryFeePiastres: 0, CompAmountPiastres: 0, CompApprovalId: null, CompApproverUserId: null, CompReason: null,
            AmountPaidPiastres: delivery ? 0 : price, SplitPayments: null, WalletProvider: null, TableNumber: null,
            CustomerName: delivery ? "عميل" : null, CustomerPhone: delivery ? "01000000000" : null, DeliveryAddress: null,
            DeliveryArea: delivery ? "المنطقة أ" : null, BusinessDayId: null,
            DeliveryStreet: delivery ? "شارع 9" : null, DeliveryServiceId: delivery ? "svc-1" : null, DeliveryServiceName: delivery ? "توصيل سريع" : null));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CheckoutOrderResult>())!;
    }

    [Fact]
    public async Task Takeaway_numbers_restart_at_one_with_every_shift()
    {
        var morning = await OpenShiftAsync();
        Assert.Equal("#1", (await SellAsync(morning)).OrderNumber);
        Assert.Equal("#2", (await SellAsync(morning)).OrderNumber);
        await CloseShiftAsync(morning, 50_000 + 20_000);

        var evening = await OpenShiftAsync();
        var first = await SellAsync(evening);
        Assert.Equal("#1", first.OrderNumber);
        Assert.Equal("#2", (await SellAsync(evening)).OrderNumber);
        // The internal sequence is still unique: it never restarts.
        Assert.Equal(4, await _factory.QueryAsync(db => db.Orders.Select(o => o.SequenceNumber).Distinct().CountAsync()));
    }

    [Fact]
    public async Task Delivery_orders_keep_their_own_count_for_the_whole_day_across_shifts()
    {
        var morning = await OpenShiftAsync();
        Assert.Equal("#1", (await SellAsync(morning)).OrderNumber);
        Assert.Equal("د1", (await SellAsync(morning, "delivery")).OrderNumber);
        Assert.Equal("#2", (await SellAsync(morning)).OrderNumber);
        Assert.Equal("د2", (await SellAsync(morning, "delivery")).OrderNumber);
        await CloseShiftAsync(morning, 50_000 + 20_000);

        var evening = await OpenShiftAsync();
        Assert.Equal("د3", (await SellAsync(evening, "delivery")).OrderNumber);
        Assert.Equal("#1", (await SellAsync(evening)).OrderNumber);
    }

    [Fact]
    public async Task Delivery_numbers_restart_with_the_next_business_day()
    {
        var shift = await OpenShiftAsync();
        Assert.Equal("د1", (await SellAsync(shift, "delivery")).OrderNumber);
        Assert.Equal("د2", (await SellAsync(shift, "delivery")).OrderNumber);
        await CloseShiftAsync(shift, 50_000);

        // The day's close itself is covered elsewhere; here only which day an order belongs to matters.
        await _factory.QueryAsync(async db =>
        {
            var day = await db.BusinessDays.SingleAsync(d => d.Status == "Open");
            day.Status = "Closed"; day.ClosedAtUtc = DateTimeOffset.UtcNow; day.ClosedBy = "test";
            db.BusinessDays.Add(new BusinessDayEntity
            {
                Id = $"bd-next-{Guid.NewGuid():N}", BusinessDate = day.BusinessDate.AddDays(1), OpenedBy = "test",
                OpenedAtUtc = DateTimeOffset.UtcNow, Status = "Open", OpenRequestId = $"open-next-{Guid.NewGuid():N}",
            });
            await db.SaveChangesAsync();
            return 0;
        });

        var nextDay = await OpenShiftAsync();
        Assert.Equal("د1", (await SellAsync(nextDay, "delivery")).OrderNumber);
    }

    [Fact]
    public async Task Two_tills_selling_at_the_same_moment_never_get_the_same_number()
    {
        var shift = await OpenShiftAsync();
        var sales = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => SellAsync(shift)));
        var deliveries = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => SellAsync(shift, "delivery")));

        Assert.Equal(Enumerable.Range(1, 8).Select(n => $"#{n}").OrderBy(s => s), sales.Select(s => s.OrderNumber).OrderBy(s => s));
        Assert.Equal(Enumerable.Range(1, 6).Select(n => $"د{n}").OrderBy(s => s), deliveries.Select(s => s.OrderNumber).OrderBy(s => s));
    }

    [Fact]
    public async Task Looking_up_a_number_finds_it_in_the_open_shift_and_day()
    {
        var morning = await OpenShiftAsync();
        await SellAsync(morning);
        await SellAsync(morning, "delivery");
        await CloseShiftAsync(morning, 50_000 + 10_000);

        var evening = await OpenShiftAsync();
        var tonight = await SellAsync(evening);                 // #1 again
        var delivery = await SellAsync(evening, "delivery");    // د2

        foreach (var typed in new[] { "1", "#1", "١" })
        {
            var found = await _client.GetFromJsonAsync<OrderDetailsDto>($"/api/orders/lookup?orderNumber={Uri.EscapeDataString(typed)}");
            Assert.Equal(tonight.OrderId, found!.Id);
        }
        foreach (var typed in new[] { "د2", "د 2", "د٢" })
        {
            var found = await _client.GetFromJsonAsync<OrderDetailsDto>($"/api/orders/lookup?orderNumber={Uri.EscapeDataString(typed)}");
            Assert.Equal(delivery.OrderId, found!.Id);
        }
    }
}
