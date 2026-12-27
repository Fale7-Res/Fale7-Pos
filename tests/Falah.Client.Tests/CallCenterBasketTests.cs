using System.Net;
using System.Text;
using System.Text.Json;
using Falah.Application.Customers;
using Falah.Application.Delivery;
using Falah.Application.Menu;
using Falah.Application.Orders;
using Falah.Application.Users;
using Xunit;
using CallCenter = Falah.Client.CallCenterWinUI;

namespace Falah.Client.Tests;

/// <summary>Owner, 2026-12-26: «في سلات في الكاشير بس، خليها في الكاشير والكول سنتر». A second call is taken while the first
/// caller is deciding: every basket keeps its own items, order type, caller, address and delivery service, and nothing is
/// sent until a basket is registered.</summary>
public sealed class CallCenterBasketTests
{
    private const string Ahmed = "01012345678";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed class Handler : HttpMessageHandler
    {
        public List<string> CheckoutIds { get; } = new();
        public TimeSpan LookupDelay { get; set; }
        public Func<HttpResponseMessage> Checkout { get; set; } = () => new(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":\"مرفوض\"}", Encoding.UTF8, "application/json") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/delivery/services") return Json(Services);
            if (path == "/api/customers/lookup" && LookupDelay > TimeSpan.Zero) await Task.Delay(LookupDelay, ct);
            if (path == "/api/customers/lookup")
                return Uri.UnescapeDataString(request.RequestUri.Query).EndsWith(Ahmed)
                    ? Json(new CustomerDto("cus-a", Ahmed, "أحمد", new[] { new CustomerAddressDto("last", "الحي السابع", "شارع محفوظ", "13", null, null, null, "svc-7", null,
                        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow) }, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow))
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            if (path == "/api/orders/checkout" && request.Content is not null)
            {
                using var body = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
                CheckoutIds.Add(body.RootElement.GetProperty("checkoutRequestId").GetString()!);
                return Checkout();
            }
            if (path.Contains("shift")) return Json(new { id = "s", status = "open", shiftId = "s" });
            return Json(Array.Empty<object>());
        }
    }

    private static HttpResponseMessage Json(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value, Web), Encoding.UTF8, "application/json") };
    private static readonly DeliveryServiceDto[] Services =
    {
        new("svc-7", "الحي السابع", 2_000, true, "owner", DateTimeOffset.UtcNow),
        new("svc-8", "الحي الثامن", 2_500, true, "owner", DateTimeOffset.UtcNow),
    };
    private static MenuProductDto Product(string id, long price) =>
        new(id, id, price, false, true, Array.Empty<MenuVariantDto>(), Array.Empty<MenuOfferDto>(), null);

    private static async Task<CallCenter.ViewModels.CallCenterViewModel> DeskAsync(Handler? handler = null)
    {
        var http = new HttpClient(handler ?? new Handler()) { BaseAddress = new Uri("http://fixture.invalid") };
        var desk = new CallCenter.ViewModels.CallCenterViewModel(new CallCenter.Services.AppSession(new CallCenter.Services.ApiClient(http))
            { CurrentUser = new UserSummaryDto("u-baskets", "كول", "cashier", new[] { "pos" }), ShiftId = "s" }, new());
        await desk.LoadDeliveryServicesCommand.ExecuteAsync(null);
        return desk;
    }

    private static void TakeOrder(CallCenter.ViewModels.CallCenterViewModel desk, string item, string name, string phone, string street, int service)
    {
        desk.SelectProductCommand.Execute(Product(item, 1_000));
        desk.CustomerPhone = phone;
        desk.CustomerName = name;
        desk.SelectedDeliveryService = desk.DeliveryServices[service];
        desk.DeliveryArea = desk.DeliveryServices[service].Name;   // typed: the service no longer writes it (2026-12-27)
        desk.DeliveryStreet = street;
        desk.DeliveryNotes = "ملاحظة " + name;
    }

    [Fact]
    public async Task The_desk_starts_with_one_active_basket()
    {
        var desk = await DeskAsync();
        var tab = Assert.Single(desk.Baskets);
        Assert.True(tab.IsActive);
        Assert.Equal("سلة 1", tab.Title);
        Assert.False(tab.CanClose);
    }

    [Fact]
    public async Task A_second_call_starts_clean_and_each_basket_comes_back_whole()
    {
        var desk = await DeskAsync();
        TakeOrder(desk, "فلافل", "منى", "0155555", "شارع أول", 0);
        desk.AddBasketCommand.Execute(null);

        Assert.Empty(desk.Cart);
        Assert.Equal(("", "", "", ""), (desk.CustomerName, desk.CustomerPhone, desk.DeliveryStreet, desk.DeliveryNotes));
        Assert.Null(desk.SelectedDeliveryService);
        Assert.Equal((1, "منى"), (desk.Baskets[0].ItemCount, desk.Baskets[0].Caller));

        TakeOrder(desk, "بيبسي", "هبة", "0122222", "شارع تاني", 1);
        desk.SwitchBasketCommand.Execute(desk.Baskets[0]);

        Assert.Equal("فلافل", Assert.Single(desk.Cart).ProductId);
        Assert.Equal(("منى", "0155555", "شارع أول", "ملاحظة منى"), (desk.CustomerName, desk.CustomerPhone, desk.DeliveryStreet, desk.DeliveryNotes));
        Assert.Equal("svc-7", desk.SelectedDeliveryService?.Id);
        Assert.Equal(3_000, desk.GrandTotalPiastres);            // 10 ج + its own 20 ج fee
        Assert.False(desk.IsDeliveryEditorOpen);
        Assert.Equal((1, "هبة"), (desk.Baskets[1].ItemCount, desk.Baskets[1].Caller));

        desk.SwitchBasketCommand.Execute(desk.Baskets[1]);
        Assert.Equal(("بيبسي", "هبة", "svc-8"), (Assert.Single(desk.Cart).ProductId, desk.CustomerName, desk.SelectedDeliveryService?.Id));
        Assert.Equal(3_500, desk.GrandTotalPiastres);
    }

    [Fact]
    public async Task A_pickup_basket_keeps_its_type_and_time()
    {
        var desk = await DeskAsync();
        desk.SetOrderTypeCommand.Execute("pickup");
        desk.CustomerName = "سعيد";
        desk.PickupDate = new DateTimeOffset(2026, 12, 27, 0, 0, 0, TimeSpan.Zero);
        desk.PickupTime = new TimeSpan(20, 30, 0);

        desk.AddBasketCommand.Execute(null);
        Assert.True(desk.IsDelivery);
        Assert.Null(desk.PickupTime);

        desk.SwitchBasketCommand.Execute(desk.Baskets[0]);
        Assert.True(desk.IsPickup);
        Assert.Equal((new TimeSpan(20, 30, 0), "سعيد"), (desk.PickupTime, desk.CustomerName));
    }

    [Fact]
    public async Task A_known_callers_typed_address_is_not_replaced_by_the_saved_one_when_the_basket_returns()
    {
        var desk = await DeskAsync();
        TakeOrder(desk, "فلافل", "أحمد", Ahmed, "شارع جديد", 1);
        desk.AddBasketCommand.Execute(null);
        desk.SwitchBasketCommand.Execute(desk.Baskets[0]);
        await Task.Yield();

        Assert.Equal(("شارع جديد", "svc-8"), (desk.DeliveryStreet, desk.SelectedDeliveryService?.Id));
        Assert.Single(desk.SavedAddresses);                       // the caller was looked up again
    }

    [Fact]
    public async Task Only_an_empty_basket_that_is_not_the_last_can_be_closed()
    {
        var desk = await DeskAsync();
        desk.CloseBasketCommand.Execute(desk.Baskets[0]);
        Assert.Single(desk.Baskets);

        desk.CustomerName = "منى";                                // a caller and no items yet is still somebody waiting
        desk.AddBasketCommand.Execute(null);
        Assert.False(desk.Baskets[0].CanClose);
        desk.CloseBasketCommand.Execute(desk.Baskets[0]);
        Assert.Equal(2, desk.Baskets.Count);

        desk.CloseBasketCommand.Execute(desk.Baskets[1]);
        Assert.True(Assert.Single(desk.Baskets).IsActive);
        Assert.Equal("منى", desk.CustomerName);
    }

    [Fact]
    public async Task Another_basket_never_sends_with_the_request_id_of_the_first()
    {
        var handler = new Handler();
        var desk = await DeskAsync(handler);
        TakeOrder(desk, "فلافل", "منى", "0155555", "شارع أول", 0);
        await desk.SubmitOrderCommand.ExecuteAsync(null);         // refused for good: the order may be corrected
        desk.AddBasketCommand.Execute(null);
        TakeOrder(desk, "بيبسي", "هبة", "0122222", "شارع تاني", 1);
        await desk.SubmitOrderCommand.ExecuteAsync(null);

        Assert.Equal(2, handler.CheckoutIds.Count);
        Assert.NotEqual(handler.CheckoutIds[0], handler.CheckoutIds[1]);
    }

    [Fact]
    public async Task Baskets_are_frozen_while_an_order_has_no_answer()
    {
        var handler = new Handler { Checkout = () => new(HttpStatusCode.InternalServerError) };
        var desk = await DeskAsync(handler);
        TakeOrder(desk, "فلافل", "منى", "0155555", "شارع أول", 0);
        await desk.SubmitOrderCommand.ExecuteAsync(null);
        Assert.True(desk.HasPendingCheckout);

        desk.AddBasketCommand.Execute(null);

        Assert.Single(desk.Baskets);
        Assert.Equal("منى", desk.CustomerName);
    }

    // Review 2026-12-26: the payment chosen for one caller went with whichever basket came on screen next.
    [Fact]
    public async Task Each_basket_keeps_its_own_payment()
    {
        var desk = await DeskAsync();
        TakeOrder(desk, "فلافل", "منى", "0155555", "شارع أول", 0);
        desk.SetPaymentMethodCommand.Execute("wallet");
        desk.WalletProvider = "vodafone";

        desk.AddBasketCommand.Execute(null);
        Assert.Equal(("cash", (string?)null), (desk.PaymentMethod, desk.WalletProvider));

        desk.SwitchBasketCommand.Execute(desk.Baskets[0]);
        Assert.Equal(("wallet", (string?)"vodafone"), (desk.PaymentMethod, desk.WalletProvider));
    }

    // Review 2026-12-26: the saved name came back over the name typed for this call (someone else calling from the number).
    [Fact]
    public async Task A_name_typed_for_a_known_number_survives_switching_baskets()
    {
        var desk = await DeskAsync(new Handler { LookupDelay = TimeSpan.FromMilliseconds(40) });
        TakeOrder(desk, "فلافل", "مدام سارة", Ahmed, "شارع جديد", 1);
        await Task.Delay(200);                       // the first lookup answers with the saved name «أحمد»
        desk.CustomerName = "مدام سارة";
        desk.AddBasketCommand.Execute(null);
        desk.SwitchBasketCommand.Execute(desk.Baskets[0]);
        await Task.Delay(200);

        Assert.Equal("مدام سارة", desk.CustomerName);
    }

    // Review 2026-12-26: F12 registered the order behind the «مسح الأوردر؟» question or the size picker.
    [Fact]
    public async Task F12_does_not_register_behind_another_window()
    {
        var desk = await DeskAsync();
        desk.IsShiftOpen = true;
        Assert.True(desk.CanRegisterByKey);

        desk.IsClearOrderOpen = true;
        Assert.False(desk.CanRegisterByKey);
        desk.IsClearOrderOpen = false;

        desk.IsOrderLookupOpen = true;
        Assert.False(desk.CanRegisterByKey);
        desk.IsOrderLookupOpen = false;

        desk.SelectProductCommand.Execute(new MenuProductDto("شاورما", "شاورما", 5_000, false, true,
            new[] { new MenuVariantDto("v1", "صغير", 5_000), new MenuVariantDto("v2", "كبير", 7_000) }, Array.Empty<MenuOfferDto>(), null));
        Assert.True(desk.IsVariantPickerOpen);
        Assert.False(desk.CanRegisterByKey);
    }
}
