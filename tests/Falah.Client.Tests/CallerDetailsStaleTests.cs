using System.Net;
using System.Text;
using System.Text.Json;
using Falah.Application.Customers;
using Falah.Application.Delivery;
using Falah.Application.Users;
using Xunit;
using Cashier = Falah.Client.CashierWinUI;
using CallCenter = Falah.Client.CallCenterWinUI;

namespace Falah.Client.Tests;

/// <summary>
/// Owner, 2026-12-21: «في حاجات بتفضل موجودة مابتتشالش بتلخبط في خدمة التوصيل». Changing the phone kept the previous
/// caller's name, address, notes and delivery service (with its fee), so an order could go out with them. A known caller
/// also gets the address of their last order filled in, on both stations.
/// </summary>
public sealed class CallerDetailsStaleTests
{
    private const string Ahmed = "01012345678", Mona = "01198765432", Nobody = "01555555555";

    private sealed class Handler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/delivery/services") return Task.FromResult(Json(Services));
            if (path == "/api/customers/lookup")
            {
                var phone = Uri.UnescapeDataString(request.RequestUri.Query.Split("phone=")[1]);
                return Task.FromResult(phone switch
                {
                    Ahmed => Json(Customer("cus-a", Ahmed, "أحمد",
                        Address("old", "مدينة نصر", "شارع قديم", "svc-8", daysAgo: 30), Address("last", "الحي السابع", "ورقة", "svc-7", daysAgo: 1))),
                    Mona => Json(Customer("cus-m", Mona, "منى")),
                    _ => new HttpResponseMessage(HttpStatusCode.NotFound),
                });
            }
            return Task.FromResult(Json(Array.Empty<object>()));
        }
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static HttpResponseMessage Json(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value, Web), Encoding.UTF8, "application/json") };
    private static readonly DeliveryServiceDto[] Services =
    {
        new("svc-7", "الحي السابع", 2_000, true, "owner", DateTimeOffset.UtcNow),
        new("svc-8", "الحي الثامن", 2_500, true, "owner", DateTimeOffset.UtcNow),
    };
    private static CustomerAddressDto Address(string id, string area, string street, string service, int daysAgo) =>
        new(id, area, street, "13", "1", "4", "جنب الجامع", service, null, DateTimeOffset.UtcNow.AddDays(-60), DateTimeOffset.UtcNow.AddDays(-daysAgo));
    private static CustomerDto Customer(string id, string phone, string name, params CustomerAddressDto[] addresses) =>
        new(id, phone, name, addresses, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
    private static HttpClient Http() => new(new Handler()) { BaseAddress = new Uri("http://fixture.invalid") };

    private static async Task<Cashier.ViewModels.CashierViewModel> TillAsync()
    {
        var till = new Cashier.Services.AppSession(new Cashier.Services.ApiClient(Http()))
            { CurrentUser = new UserSummaryDto("u", "كاشير", "cashier", new[] { "pos" }), ShiftId = "s" }.GetCashier(new());
        till.OrderType = "delivery";
        await till.LoadDeliveryServicesCommand.ExecuteAsync(null);
        return till;
    }

    private static async Task<CallCenter.ViewModels.CallCenterViewModel> DeskAsync()
    {
        var desk = new CallCenter.ViewModels.CallCenterViewModel(new CallCenter.Services.AppSession(new CallCenter.Services.ApiClient(Http()))
            { CurrentUser = new UserSummaryDto("u", "كول", "cashier", new[] { "pos" }) }, new());
        await desk.LoadDeliveryServicesCommand.ExecuteAsync(null);
        return desk;
    }

    [Fact]
    public async Task Call_center_a_known_caller_gets_the_last_address_with_its_service()
    {
        var desk = await DeskAsync();
        desk.CustomerPhone = Ahmed;
        await Until(() => desk.CustomerName == "أحمد");
        Assert.Equal(("ورقة", "svc-7"), (desk.DeliveryStreet, desk.SelectedDeliveryService?.Id));
    }

    [Fact]
    public async Task Till_a_complete_phone_finds_the_caller_by_itself_and_fills_the_last_address()
    {
        var till = await TillAsync();
        till.CustomerPhone = Ahmed;
        await Until(() => till.CustomerName == "أحمد");
        Assert.Equal(("ورقة", "svc-7"), (till.DeliveryStreet, till.SelectedDeliveryService?.Id));
    }

    [Theory]
    [InlineData(Mona, "منى")]
    [InlineData(Nobody, "")]
    public async Task Call_center_another_phone_keeps_nothing_of_the_previous_caller(string phone, string name)
    {
        var desk = await DeskAsync();
        desk.CustomerPhone = Ahmed;
        await Until(() => desk.CustomerName == "أحمد");
        desk.DeliveryNotes = "رن الجرس مرتين";

        desk.CustomerPhone = phone;
        await Until(() => !desk.IsLookingUpCustomer && desk.CustomerLookupNote is not null);

        Assert.Equal((name, "", "", "", "", "", "", ""), (desk.CustomerName, desk.DeliveryArea, desk.DeliveryStreet, desk.DeliveryBuilding,
            desk.DeliveryFloor, desk.DeliveryApartment, desk.DeliveryLandmark, desk.DeliveryNotes));
        Assert.Null(desk.SelectedDeliveryService);
        Assert.Equal("", desk.DeliveryServiceQuery);
    }

    [Theory]
    [InlineData(Mona, "منى")]
    [InlineData(Nobody, "")]
    public async Task Till_another_phone_keeps_nothing_of_the_previous_caller(string phone, string name)
    {
        var till = await TillAsync();
        till.CustomerPhone = Ahmed;
        await till.LookupCustomerCommand.ExecuteAsync(null);
        till.SelectedSavedAddress = till.SavedAddresses.First(a => a.Id == "last");
        till.DeliveryNotes = "رن الجرس مرتين";

        till.CustomerPhone = phone;
        await till.LookupCustomerCommand.ExecuteAsync(null);

        Assert.Equal((name, "", "", "", "", "", "", ""), (till.CustomerName, till.DeliveryArea, till.DeliveryStreet, till.DeliveryBuilding,
            till.DeliveryFloor, till.DeliveryApartment, till.DeliveryLandmark, till.DeliveryNotes));
        Assert.Null(till.SelectedDeliveryService);
        Assert.Equal("", till.DeliveryServiceQuery);
    }

    [Fact]
    public async Task Details_typed_for_a_new_caller_go_when_a_different_phone_is_typed()
    {
        var desk = await DeskAsync();
        var till = await TillAsync();
        desk.CustomerPhone = Nobody; desk.CustomerName = "سيد"; desk.DeliveryStreet = "شارع سيد";
        till.CustomerPhone = Nobody; till.CustomerName = "سيد"; till.DeliveryStreet = "شارع سيد";

        desk.CustomerPhone = Mona; till.CustomerPhone = Mona;

        Assert.Equal(("", ""), (desk.DeliveryStreet, till.DeliveryStreet));
    }

    /// <summary>Reading the number back and fixing a digit must not cost the operator the address just typed.</summary>
    [Fact]
    public async Task Details_typed_for_a_new_caller_stay_when_a_digit_of_the_phone_is_corrected()
    {
        var desk = await DeskAsync();
        var till = await TillAsync();
        desk.CustomerPhone = Nobody; desk.CustomerName = "سيد"; desk.DeliveryStreet = "شارع سيد";
        till.CustomerPhone = Nobody; till.CustomerName = "سيد"; till.DeliveryStreet = "شارع سيد";

        foreach (var typed in new[] { "0155555555", "01555555556" }) { desk.CustomerPhone = typed; till.CustomerPhone = typed; }

        Assert.Equal(("سيد", "شارع سيد"), (desk.CustomerName, desk.DeliveryStreet));
        Assert.Equal(("سيد", "شارع سيد"), (till.CustomerName, till.DeliveryStreet));
    }

    [Fact]
    public async Task A_name_and_address_typed_before_the_phone_stay_while_the_phone_is_typed()
    {
        var desk = await DeskAsync();
        var till = await TillAsync();
        desk.CustomerName = "سيد"; desk.DeliveryStreet = "شارع سيد";
        till.CustomerName = "سيد"; till.DeliveryStreet = "شارع سيد";

        for (var n = 1; n <= Nobody.Length; n++) { desk.CustomerPhone = Nobody[..n]; till.CustomerPhone = Nobody[..n]; }

        Assert.Equal(("سيد", "شارع سيد"), (desk.CustomerName, desk.DeliveryStreet));
        Assert.Equal(("سيد", "شارع سيد"), (till.CustomerName, till.DeliveryStreet));
    }

    [Fact]
    public async Task An_address_already_typed_is_not_replaced_by_the_saved_one()
    {
        var desk = await DeskAsync();
        desk.DeliveryStreet = "شارع جديد";
        desk.CustomerPhone = Ahmed;
        await Until(() => desk.CustomerName == "أحمد");
        Assert.Equal("شارع جديد", desk.DeliveryStreet);
    }

    [Fact]
    public async Task Picking_another_saved_address_drops_the_notes_of_the_first()
    {
        var desk = await DeskAsync();
        desk.CustomerPhone = Ahmed;
        await Until(() => desk.CustomerName == "أحمد");
        desk.SelectedSavedAddress = desk.SavedAddresses.First(a => a.Id == "last");
        desk.DeliveryNotes = "الدور الأول شمال";

        desk.SelectedSavedAddress = desk.SavedAddresses.First(a => a.Id == "old");

        Assert.Equal("", desk.DeliveryNotes);
    }

    [Fact]
    public async Task Choosing_the_service_fills_an_empty_area_and_follows_a_change_but_never_replaces_a_typed_one()
    {
        var desk = await DeskAsync();
        var till = await TillAsync();

        desk.SelectedDeliveryService = desk.DeliveryServices[0]; till.SelectedDeliveryService = till.DeliveryServices[0];
        Assert.Equal(("الحي السابع", "الحي السابع"), (desk.DeliveryArea, till.DeliveryArea));

        desk.SearchDeliveryServices("الثا"); till.SearchDeliveryServices("الثا");   // retyped: nothing chosen for a moment
        desk.SelectedDeliveryService = desk.DeliveryServices[1]; till.SelectedDeliveryService = till.DeliveryServices[1];
        Assert.Equal(("الحي الثامن", "الحي الثامن"), (desk.DeliveryArea, till.DeliveryArea));

        desk.DeliveryArea = till.DeliveryArea = "مكتوبة بالإيد";
        desk.SelectedDeliveryService = desk.DeliveryServices[0]; till.SelectedDeliveryService = till.DeliveryServices[0];
        Assert.Equal(("مكتوبة بالإيد", "مكتوبة بالإيد"), (desk.DeliveryArea, till.DeliveryArea));
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition(), "timed out waiting for the lookup");
    }
}
