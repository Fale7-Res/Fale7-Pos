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

/// <summary>Owner, 2026-12-25, kept when the delivery fields went back to how they were (2026-12-27, «زي قبل 25 ديسمبر بالظبط»):
/// nothing of the previous caller - the address, the service, its fee - stays after another number, and a till that leaves
/// delivery and comes back starts empty.</summary>
public sealed class DeliveryLeftoverTests
{
    private const string Phone = "01012345678", Unknown = "01198765432";

    private sealed class Handler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/delivery/services") return Task.FromResult(Json(Services));
            if (path == "/api/customers/lookup")
                return Task.FromResult(request.RequestUri.Query.EndsWith(Phone)
                    ? Json(new CustomerDto("cus", Phone, "أحمد", new[]
                    {
                        new CustomerAddressDto("last", "الحي السابع", "ورقة", "13", "1", "4", null, "svc-7", null, DateTimeOffset.UtcNow.AddDays(-60), DateTimeOffset.UtcNow.AddDays(-1)),
                    }, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow))
                    : new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(Json(Array.Empty<object>()));
        }
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static HttpResponseMessage Json(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value, Web), Encoding.UTF8, "application/json") };
    private static readonly DeliveryServiceDto[] Services =
    {
        new("svc-7", "الحي السابع", 3_000, true, "owner", DateTimeOffset.UtcNow),
        new("svc-8", "الحي الثامن", 2_500, true, "owner", DateTimeOffset.UtcNow),
    };
    private static HttpClient Http() => new(new Handler()) { BaseAddress = new Uri("http://fixture.invalid") };
    private static readonly UserSummaryDto Cashier1 = new("u", "كاشير", "cashier", new[] { "pos" });

    private static async Task<Cashier.ViewModels.CashierViewModel> TillAsync(string phone)
    {
        var till = new Cashier.Services.AppSession(new Cashier.Services.ApiClient(Http())) { CurrentUser = Cashier1, ShiftId = "s" }.GetCashier(new());
        till.OrderType = "delivery";
        await till.LoadDeliveryServicesCommand.ExecuteAsync(null);
        till.CustomerPhone = phone;
        await till.LookupCustomerCommand.ExecuteAsync(null);
        return till;
    }

    private static async Task<CallCenter.ViewModels.CallCenterViewModel> DeskAsync(string phone)
    {
        var desk = new CallCenter.ViewModels.CallCenterViewModel(new CallCenter.Services.AppSession(new CallCenter.Services.ApiClient(Http())) { CurrentUser = Cashier1 }, new());
        await desk.LoadDeliveryServicesCommand.ExecuteAsync(null);
        desk.CustomerPhone = phone;
        await desk.LookupCustomerCommand.ExecuteAsync(null);
        return desk;
    }

    [Fact]
    public async Task Another_number_empties_the_address_and_the_service()
    {
        var till = await TillAsync(Phone); var desk = await DeskAsync(Phone);
        Assert.Equal(("ورقة", "svc-7"), (till.DeliveryStreet, till.SelectedDeliveryService?.Id));
        Assert.Equal(("ورقة", "svc-7"), (desk.DeliveryStreet, desk.SelectedDeliveryService?.Id));

        till.CustomerPhone = desk.CustomerPhone = Unknown;

        Assert.Equal(("", null, ""), (till.DeliveryStreet, till.SelectedDeliveryService, till.DeliveryServiceQuery));
        Assert.Equal(("", null, ""), (desk.DeliveryStreet, desk.SelectedDeliveryService, desk.DeliveryServiceQuery));
    }

    [Fact]
    public async Task Leaving_delivery_on_the_till_and_coming_back_starts_empty()
    {
        var till = await TillAsync(Unknown);
        till.Cart.Add(new Cashier.Models.CartLine { ProductId = "p", ProductName = "صنف", UnitPricePiastres = 10_000 });
        till.CustomerName = "منى";
        till.DeliveryStreet = "عباس العقاد";
        till.SelectedDeliveryService = till.DeliveryServices[0];
        till.IsDeliveryEditorOpen = false;

        till.OrderType = "takeaway";
        till.OrderType = "delivery";

        Assert.Equal(("", "", "", null), (till.CustomerPhone, till.CustomerName, till.DeliveryStreet, till.SelectedDeliveryService));
        Assert.Equal(10_000, till.GrandTotalPiastres);   // no delivery fee left over
    }
}
