namespace Falah.Server.IntegrationTests;

using System.Net.Http.Json;
using Falah.Application.BusinessDay;
using Falah.Application.Orders;
using Falah.Application.Shifts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// Owner, 2026-12-11: «كمان لوحده مع كل أوردر كاش يتدفع على الكاشير، وكل مره ولو كان زحمه ومفتوح ولسه بيضرب اوردرات» - every
/// order paid in cash at the till queues a drawer opening for the station wired to the drawer, every time, with no reason to
/// type and no manager. Card, transfer, cash-on-delivery, a pickup left to pay later and the call center open nothing. The
/// opening is a hardware command only: it never moves money and a drawer that does not open changes nothing about the sale.
/// </summary>
public class CashDrawerOnCashSaleTests : IAsyncLifetime
{
    private FalahApiFactory _factory = default!;
    private HttpClient _client = default!;
    private string _cashierId = default!, _managerId = default!, _productId = default!, _shiftId = default!;

    public async Task InitializeAsync()
    {
        _factory = new FalahApiFactory();
        _client = _factory.CreateAuthenticatedClient();
        _cashierId = await _factory.SeedUserAsync("كاشير الدرج", "cashier", "pos", "shifts_open_own", "shifts_blind_close");
        _managerId = await _factory.SeedUserAsync("المدير", "manager", "all");
        _factory.StationUserId = _managerId;
        await _factory.FundMainAccountAsync();
        await _factory.SeedDeliveryServiceAsync("svc-1", 0, "توصيل سريع");
        _productId = await _factory.SeedProductAsync(5000, "ساندوتش");
        (await _client.PostAsJsonAsync("/api/business-day/open", new OpenBusinessDayRequest($"bd-{Guid.NewGuid():N}", _managerId))).EnsureSuccessStatusCode();
        var shift = await _client.PostAsJsonAsync("/api/shifts/open", new OpenShiftRequest($"open-{Guid.NewGuid():N}", "صباحية", _cashierId, 50000));
        shift.EnsureSuccessStatusCode();
        _shiftId = (await shift.Content.ReadFromJsonAsync<OpenShiftResult>())!.ShiftId;
    }

    public Task DisposeAsync() { _factory.Dispose(); return Task.CompletedTask; }

    private Task<HttpResponseMessage> CheckoutAsync(string requestId, string orderType, string method, long paid,
        bool payOnCollection = false, string? printRoute = null, IReadOnlyList<CheckoutSplitRequest>? splits = null) =>
        _client.PostAsJsonAsync("/api/orders/checkout", new CheckoutOrderRequest(
            CheckoutRequestId: requestId, CashierId: _cashierId, ShiftId: _shiftId, OrderType: orderType, PaymentMethod: method,
            Items: new[] { new CheckoutItemRequest(_productId, null, 1, null, null) },
            DiscountPiastres: 0, DeliveryFeePiastres: 0, CompAmountPiastres: 0, CompApprovalId: null, CompApproverUserId: null, CompReason: null,
            AmountPaidPiastres: paid, SplitPayments: splits, WalletProvider: null, TableNumber: null,
            CustomerName: "أحمد", CustomerPhone: "01012345678", DeliveryAddress: null,
            DeliveryArea: orderType == "delivery" ? "المعادي" : null, BusinessDayId: null,
            DeliveryStreet: orderType == "delivery" ? "شارع 9" : null, DeliveryServiceId: orderType == "delivery" ? "svc-1" : null,
            DeliveryServiceName: orderType == "delivery" ? "توصيل سريع" : null, CustomerPrintRoute: printRoute, PayOnCollection: payOnCollection));

    private Task<List<Falah.Infrastructure.Persistence.Entities.CashDrawerOpenEntity>> DrawerOpensAsync() =>
        _factory.QueryAsync(db => db.CashDrawerOpens.AsNoTracking().ToListAsync());

    [Fact]
    public async Task A_cash_sale_at_the_till_opens_the_drawer_every_time_and_a_replay_does_not_open_it_again()
    {
        var first = $"req-{Guid.NewGuid():N}";
        (await CheckoutAsync(first, "takeaway", "cash", 5000)).EnsureSuccessStatusCode();
        (await CheckoutAsync($"req-{Guid.NewGuid():N}", "takeaway", "cash", 10000)).EnsureSuccessStatusCode();   // the drawer is still open: again
        (await CheckoutAsync(first, "takeaway", "cash", 5000)).EnsureSuccessStatusCode();                        // a retry of the first sale

        var opens = await DrawerOpensAsync();
        Assert.Equal(2, opens.Count);
        var open = Assert.Single(opens, o => o.Id == $"cash-drawer-sale-{first}");
        Assert.Equal(("Requested", "كاشير الدرج", _shiftId, (string?)null), (open.Status, open.RequestedBy, open.ShiftId, open.ApprovedBy));
        Assert.Contains("بيع نقدي", open.Reason);
    }

    [Fact]
    public async Task A_split_with_a_cash_part_opens_the_drawer()
    {
        (await CheckoutAsync($"req-{Guid.NewGuid():N}", "takeaway", "multi", 5000,
            splits: new[] { new CheckoutSplitRequest("cash", 2000), new CheckoutSplitRequest("card", 3000) })).EnsureSuccessStatusCode();
        Assert.Single(await DrawerOpensAsync());
    }

    [Fact]
    public async Task Card_cash_on_delivery_a_pickup_paid_later_and_the_call_center_open_nothing()
    {
        (await CheckoutAsync($"req-{Guid.NewGuid():N}", "takeaway", "card", 5000)).EnsureSuccessStatusCode();
        (await CheckoutAsync($"req-{Guid.NewGuid():N}", "delivery", "cash", 0)).EnsureSuccessStatusCode();
        (await CheckoutAsync($"req-{Guid.NewGuid():N}", "pickup", "cash", 0, payOnCollection: true)).EnsureSuccessStatusCode();
        (await CheckoutAsync($"req-{Guid.NewGuid():N}", "pickup", "cash", 0, payOnCollection: true, printRoute: "CallCenter")).EnsureSuccessStatusCode();

        Assert.Empty(await DrawerOpensAsync());
    }

    [Fact]
    public async Task Collecting_a_pickup_in_cash_opens_the_drawer_and_by_card_does_not()
    {
        var cashPickup = (await (await CheckoutAsync($"req-{Guid.NewGuid():N}", "pickup", "cash", 0, payOnCollection: true)).Content.ReadFromJsonAsync<CheckoutOrderResult>())!;
        var cardPickup = (await (await CheckoutAsync($"req-{Guid.NewGuid():N}", "pickup", "cash", 0, payOnCollection: true)).Content.ReadFromJsonAsync<CheckoutOrderResult>())!;
        var collect = $"col-{Guid.NewGuid():N}";

        (await _client.PostAsJsonAsync("/api/orders/collect-pickup", new CollectPickupPaymentRequest(collect, cashPickup.OrderId, _cashierId, _shiftId, "cash", 5000))).EnsureSuccessStatusCode();
        (await _client.PostAsJsonAsync("/api/orders/collect-pickup", new CollectPickupPaymentRequest($"col-{Guid.NewGuid():N}", cardPickup.OrderId, _cashierId, _shiftId, "card", 5000))).EnsureSuccessStatusCode();

        var open = Assert.Single(await DrawerOpensAsync());
        Assert.Equal($"cash-drawer-collect-{collect}", open.Id);
    }

    [Fact]
    public async Task The_drawer_station_claims_the_opening_of_a_cash_sale()
    {
        (await CheckoutAsync($"req-{Guid.NewGuid():N}", "takeaway", "cash", 5000)).EnsureSuccessStatusCode();

        using var scope = _factory.Services.CreateScope();
        var queue = scope.ServiceProvider.GetRequiredService<Falah.Infrastructure.CashDrawer.CashDrawerKickQueue>();
        var claimed = await queue.ClaimAsync("RECEIPT-PC", "طابعة الكاشير", TimeSpan.FromSeconds(30));

        Assert.Single(claimed);
        Assert.Empty(await queue.ClaimAsync("RECEIPT-PC", "طابعة الكاشير", TimeSpan.FromSeconds(30)));   // once only
    }
}
