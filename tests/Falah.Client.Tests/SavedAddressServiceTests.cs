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
/// Owner, 2026-12-08: «بدوس على المحفوظ ميجبش خدمة التوصيل صح». Picking a saved address filled the street and building
/// but not the delivery service. At the till, opening the address editor reloads the services; an address picked while
/// that load was on its way had its service put back to what was selected before the load (nothing). At the call center
/// an address saved without a service kept the service of the previous call.
/// </summary>
public sealed class SavedAddressServiceTests
{
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request);
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static HttpResponseMessage Json(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value, Web), Encoding.UTF8, "application/json") };

    private static readonly DeliveryServiceDto Seventh = new("svc-7", "الحي السابع", 2_000, true, "owner", DateTimeOffset.UtcNow);
    private static readonly DeliveryServiceDto Eighth = new("svc-8", "الحي الثامن", 2_500, true, "owner", DateTimeOffset.UtcNow);
    private static readonly DeliveryServiceDto[] Services = { Seventh, Eighth };

    private static CustomerAddressDto Address(string? serviceId, string area = "مج2") =>
        new("addr-1", area, "ورقة", "13", "1", "4", null, serviceId, serviceId is null ? null : "الحي السابع", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    /// <summary>Answers the services list only when <paramref name="release"/> completes; everything else is empty.</summary>
    private static HttpClient Server(Task release) => new(new Handler(async r =>
    {
        if (r.RequestUri!.AbsolutePath == "/api/delivery/services") { await release; return Json(Services); }
        return Json(Array.Empty<object>());
    })) { BaseAddress = new Uri("http://fixture.invalid") };

    private static Cashier.ViewModels.CashierViewModel Till(HttpClient http) =>
        new Cashier.Services.AppSession(new Cashier.Services.ApiClient(http))
        { CurrentUser = new UserSummaryDto("u", "كاشير", "cashier", new[] { "pos" }), ShiftId = "s" }.GetCashier(new());

    private static CallCenter.ViewModels.CallCenterViewModel Desk(HttpClient http) =>
        new(new CallCenter.Services.AppSession(new CallCenter.Services.ApiClient(http))
        { CurrentUser = new UserSummaryDto("u", "كول", "cashier", new[] { "pos" }) }, new());

    [Fact]
    public async Task At_the_till_an_address_picked_while_the_services_load_keeps_its_service()
    {
        var release = new TaskCompletionSource();
        var till = Till(Server(release.Task));
        var load = till.LoadDeliveryServicesCommand.ExecuteAsync(null);   // what opening the address editor starts

        var home = Address("svc-7");
        till.SavedAddresses.Add(home);
        till.SelectedSavedAddress = home;
        release.SetResult();
        await load;

        Assert.Equal("svc-7", till.SelectedDeliveryService?.Id);
    }

    [Fact]
    public async Task At_the_call_center_an_address_picked_while_the_services_load_keeps_its_service()
    {
        var release = new TaskCompletionSource();
        var desk = Desk(Server(release.Task));
        var load = desk.LoadDeliveryServicesCommand.ExecuteAsync(null);

        var home = Address("svc-7");
        desk.SavedAddresses.Add(home);
        desk.SelectedSavedAddress = home;
        release.SetResult();
        await load;

        Assert.Equal("svc-7", desk.SelectedDeliveryService?.Id);
    }

    [Fact]
    public async Task At_the_call_center_an_address_saved_without_a_service_does_not_keep_the_previous_one()
    {
        var desk = Desk(Server(Task.CompletedTask));
        await desk.LoadDeliveryServicesCommand.ExecuteAsync(null);
        desk.SelectedDeliveryService = Eighth;   // from the call before, or typed before the address was picked

        var old = Address(serviceId: null);
        desk.SavedAddresses.Add(old);
        desk.SelectedSavedAddress = old;

        Assert.Null(desk.SelectedDeliveryService);
    }

    [Fact]
    public async Task An_address_saved_without_a_service_takes_the_service_named_like_its_area_in_both_apps()
    {
        var desk = Desk(Server(Task.CompletedTask));
        await desk.LoadDeliveryServicesCommand.ExecuteAsync(null);
        var till = Till(Server(Task.CompletedTask));
        await till.LoadDeliveryServicesCommand.ExecuteAsync(null);
        var old = Address(serviceId: null, area: "الحى السابع");   // spelled with ى, as typed years ago

        desk.SavedAddresses.Add(old);
        desk.SelectedSavedAddress = old;
        till.SavedAddresses.Add(old);
        till.SelectedSavedAddress = old;

        Assert.Equal("svc-7", desk.SelectedDeliveryService?.Id);
        Assert.Equal("svc-7", till.SelectedDeliveryService?.Id);
    }
}
