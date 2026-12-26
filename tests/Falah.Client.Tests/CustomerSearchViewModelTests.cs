using System.Net;
using System.Text;
using System.Text.Json;
using Falah.Application.Customers;
using Falah.Application.Delivery;
using Falah.Application.Users;
using Falah.Client.Ordering;
using Xunit;
using Cashier = Falah.Client.CashierWinUI;
using CallCenter = Falah.Client.CallCenterWinUI;

namespace Falah.Client.Tests;

/// <summary>Owner, 2026-12-25 (the customer bar): one search box - digits search phones, letters names and streets; Enter takes
/// the first row, which fills the customer, the address and its service; another text empties the bar, the items stay.</summary>
public sealed class CustomerSearchViewModelTests
{
    private const string Phone = "01012345678", Broken = "01055555555", Other = "01077777777";

    private sealed class Handler : HttpMessageHandler
    {
        public readonly List<string> Searches = new();
        public TaskCompletionSource? HoldShortSearch;

        private static readonly CustomerAddressDto Last = new("last", "الحي السابع", "ورقة", "13", "1", "4", null, "svc-7", null, DateTimeOffset.UtcNow.AddDays(-60), DateTimeOffset.UtcNow.AddDays(-1));
        private static readonly CustomerAddressDto Old = new("old", "الحي الثامن", "شارع قديم", null, null, null, null, "svc-8", null, DateTimeOffset.UtcNow.AddDays(-60), DateTimeOffset.UtcNow.AddDays(-30));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = Uri.UnescapeDataString(request.RequestUri.Query);
            if (path == "/api/delivery/services") return Json(Services);
            if (path == "/api/customers/search")
            {
                var q = query["?q=".Length..];
                Searches.Add(q);
                if (q == "010" && HoldShortSearch is not null)
                {
                    await HoldShortSearch.Task;
                    return Json(new[] { Row("other", "سارة", Other, null, null) });
                }
                if (q == "سارة") return Json(new[] { Row("broken", "سارة", Broken, null, null) });
                if (q == "منقطع") return new(HttpStatusCode.ServiceUnavailable);
                return Json(new[] { Row("cus", "أحمد", Phone, Last, "الحي السابع"), Row("cus", "أحمد", Phone, Old, "الحي الثامن") });
            }
            if (path == "/api/customers/lookup")
            {
                if (query.EndsWith(Phone)) return Json(new CustomerDto("cus", Phone, "أحمد", new List<CustomerAddressDto> { Last, Old }, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
                if (query.EndsWith(Broken)) return new(HttpStatusCode.InternalServerError);
                return new(HttpStatusCode.NotFound);
            }
            return Json(Array.Empty<object>());
        }

        private static CustomerSearchRowDto Row(string id, string name, string phone, CustomerAddressDto? address, string? service) =>
            new(id, name, phone, address?.Id, address is null ? null : CustomerBarRules.LineOf(address), address?.ServiceId, service, address?.LastUsedAtUtc);
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static HttpResponseMessage Json(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value, Web), Encoding.UTF8, "application/json") };
    private static readonly DeliveryServiceDto[] Services =
    {
        new("svc-7", "الحي السابع", 3_000, true, "owner", DateTimeOffset.UtcNow),
        new("svc-8", "الحي الثامن", 2_500, true, "owner", DateTimeOffset.UtcNow),
    };

    private static async Task<Cashier.ViewModels.CashierViewModel> TillAsync(Handler handler)
    {
        var till = new Cashier.Services.AppSession(new Cashier.Services.ApiClient(new HttpClient(handler) { BaseAddress = new Uri("http://fixture.invalid") }))
            { CurrentUser = new UserSummaryDto("u", "كاشير", "cashier", new[] { "pos" }), ShiftId = "s" }.GetCashier(new());
        till.OrderType = "delivery";
        await till.LoadDeliveryServicesCommand.ExecuteAsync(null);
        return till;
    }

    private static async Task<CallCenter.ViewModels.CallCenterViewModel> DeskAsync(Handler handler)
    {
        var desk = new CallCenter.ViewModels.CallCenterViewModel(new CallCenter.Services.AppSession(new CallCenter.Services.ApiClient(
            new HttpClient(handler) { BaseAddress = new Uri("http://fixture.invalid") })) { CurrentUser = new UserSummaryDto("u", "كول", "cashier", new[] { "pos" }) }, new());
        await desk.LoadDeliveryServicesCommand.ExecuteAsync(null);
        return desk;
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    [Fact]
    public async Task Results_appear_while_digits_are_typed()
    {
        var till = await TillAsync(new()); var desk = await DeskAsync(new());

        till.CustomerSearchText = desk.CustomerSearchText = "0101";
        await Until(() => till.CustomerSearchResults.Count == 2 && desk.CustomerSearchResults.Count == 2);

        Assert.True(till.IsCustomerSearchOpen && desk.IsCustomerSearchOpen);
        Assert.Equal(new[] { "last", "old" }, desk.CustomerSearchResults.Select(r => r.AddressId));
    }

    [Fact]
    public async Task Two_digits_or_one_letter_search_nothing()
    {
        var handler = new Handler();
        var desk = await DeskAsync(handler);

        desk.CustomerSearchText = "01";
        await Task.Delay(400);
        desk.CustomerSearchText = "س";
        await Task.Delay(400);

        Assert.Empty(handler.Searches);
        Assert.Empty(desk.CustomerSearchResults);
    }

    [Fact]
    public async Task Enter_takes_the_first_row_and_fills_the_customer_the_address_and_its_service()
    {
        var till = await TillAsync(new()); var desk = await DeskAsync(new());
        var chosen = 0;
        till.CustomerChosen += (_, _) => chosen++; desk.CustomerChosen += (_, _) => chosen++;

        // Enter pressed before the results arrived still takes the first row.
        till.CustomerSearchText = desk.CustomerSearchText = "0101";
        await till.PickFirstSearchResultCommand.ExecuteAsync(null); await desk.PickFirstSearchResultCommand.ExecuteAsync(null);

        Assert.Equal(("أحمد", Phone, "last", "svc-7"), (till.CustomerName, till.CustomerPhone, till.SelectedSavedAddress?.Id, till.SelectedDeliveryService?.Id));
        Assert.Equal(("أحمد", Phone, "last", "svc-7"), (desk.CustomerName, desk.CustomerPhone, desk.SelectedSavedAddress?.Id, desk.SelectedDeliveryService?.Id));
        Assert.Equal(2, chosen);
        Assert.Equal(Phone, desk.CustomerSearchText);
        await Task.Delay(400);   // the search that was waiting does not open the list again
        Assert.False(till.IsCustomerSearchOpen || desk.IsCustomerSearchOpen);
        Assert.True(till.IsDeliveryReady && desk.IsDeliveryReady);
    }

    [Fact]
    public async Task Picking_a_row_with_another_address_selects_that_card()
    {
        var till = await TillAsync(new()); var desk = await DeskAsync(new());
        till.CustomerSearchText = desk.CustomerSearchText = "0101";
        await Until(() => till.CustomerSearchResults.Count == 2 && desk.CustomerSearchResults.Count == 2);

        await till.PickCustomerSearchResultCommand.ExecuteAsync(till.CustomerSearchResults[1]);
        await desk.PickCustomerSearchResultCommand.ExecuteAsync(desk.CustomerSearchResults[1]);

        Assert.Equal(("old", "svc-8", "شارع قديم"), (till.SelectedSavedAddress?.Id, till.SelectedDeliveryService?.Id, till.DeliveryAddressLine));
        Assert.Equal(("old", "svc-8", "شارع قديم"), (desk.SelectedSavedAddress?.Id, desk.SelectedDeliveryService?.Id, desk.DeliveryAddressLine));
        Assert.True(desk.SavedAddressCards.Single(c => c.Address.Id == "old").IsSelected);
    }

    [Fact]
    public async Task Stale_search_answer_is_ignored()
    {
        var a = new Handler { HoldShortSearch = new() }; var b = new Handler { HoldShortSearch = new() };
        var till = await TillAsync(a); var desk = await DeskAsync(b);

        till.CustomerSearchText = desk.CustomerSearchText = "010";
        await Until(() => a.Searches.Contains("010") && b.Searches.Contains("010"));
        till.CustomerSearchText = desk.CustomerSearchText = "0101";
        await Until(() => till.CustomerSearchResults.Count == 2 && desk.CustomerSearchResults.Count == 2);
        a.HoldShortSearch.SetResult(); b.HoldShortSearch.SetResult();
        await Task.Delay(100);

        Assert.All(till.CustomerSearchResults, r => Assert.Equal(Phone, r.Phone));
        Assert.All(desk.CustomerSearchResults, r => Assert.Equal(Phone, r.Phone));
    }

    // Review 2026-12-26: Enter after a search that failed cleared its warning and went on as a new customer.
    [Fact]
    public async Task Enter_after_a_failed_search_keeps_the_warning_and_starts_no_new_customer()
    {
        var till = await TillAsync(new()); var desk = await DeskAsync(new());
        till.CustomerSearchText = desk.CustomerSearchText = "منقطع";

        await till.PickFirstSearchResultCommand.ExecuteAsync(null); await desk.PickFirstSearchResultCommand.ExecuteAsync(null);

        Assert.StartsWith("تعذر البحث", till.CustomerSearchError);
        Assert.StartsWith("تعذر البحث", desk.CustomerSearchError);
        Assert.True(till.IsCustomerSearchOpen && desk.IsCustomerSearchOpen);
        Assert.Equal(("منقطع", "منقطع"), (till.CustomerSearchText, desk.CustomerSearchText));
    }

    [Fact]
    public async Task Failed_lookup_from_the_bar_is_not_a_new_customer()
    {
        var till = await TillAsync(new()); var desk = await DeskAsync(new());
        var chosen = 0;
        till.CustomerChosen += (_, _) => chosen++; desk.CustomerChosen += (_, _) => chosen++;
        till.CustomerSearchText = desk.CustomerSearchText = "سارة";
        await Until(() => till.CustomerSearchResults.Count == 1 && desk.CustomerSearchResults.Count == 1);

        await till.PickFirstSearchResultCommand.ExecuteAsync(null); await desk.PickFirstSearchResultCommand.ExecuteAsync(null);

        Assert.True(till.CustomerLookupFailed && desk.CustomerLookupFailed);
        Assert.StartsWith("تعذر البحث عن العميل", till.CustomerLookupMessage);
        Assert.StartsWith("تعذر البحث عن العميل", desk.CustomerLookupNote);
        Assert.Equal(("", ""), (till.CustomerName, till.DeliveryAddressLine));
        Assert.Equal(("", ""), (desk.CustomerName, desk.DeliveryAddressLine));
        Assert.Equal(0, chosen);
    }

    [Fact]
    public async Task Typing_another_name_after_a_chosen_customer_empties_the_bar_and_keeps_the_items()
    {
        var till = await TillAsync(new()); var desk = await DeskAsync(new());
        till.Cart.Add(new Cashier.Models.CartLine { ProductId = "p", ProductName = "صنف", UnitPricePiastres = 10_000 });
        desk.Cart.Add(new CallCenter.Models.CartLine { ProductId = "p", ProductName = "صنف", UnitPricePiastres = 10_000 });

        // A complete number typed in the search box finds the customer on its own.
        till.CustomerSearchText = desk.CustomerSearchText = Phone;
        await Until(() => till.CustomerId is not null && desk.CustomerId is not null && till.SelectedDeliveryService is not null && desk.SelectedDeliveryService is not null);
        Assert.Equal(("أحمد", "أحمد"), (till.CustomerName, desk.CustomerName));

        till.CustomerSearchText = desk.CustomerSearchText = "سارة";

        Assert.Equal(("", "", "", null, null), (till.CustomerPhone, till.CustomerName, till.DeliveryAddressLine, till.SelectedDeliveryService, till.CustomerId));
        Assert.Equal(("", "", "", null, null), (desk.CustomerPhone, desk.CustomerName, desk.DeliveryAddressLine, desk.SelectedDeliveryService, desk.CustomerId));
        Assert.Single(till.Cart); Assert.Single(desk.Cart);
    }

    [Fact]
    public async Task Emptying_the_search_empties_a_new_callers_details_too()
    {
        var till = await TillAsync(new()); var desk = await DeskAsync(new());
        till.CustomerSearchText = desk.CustomerSearchText = "01198765432";
        await Until(() => !till.IsLookingUpCustomer && !desk.IsLookingUpCustomer);
        till.CustomerName = desk.CustomerName = "منى";
        till.DeliveryAddressLine = desk.DeliveryAddressLine = "عباس العقاد عمارة 12";

        till.CustomerSearchText = desk.CustomerSearchText = "";

        Assert.Equal(("", "", ""), (till.CustomerPhone, till.CustomerName, till.DeliveryAddressLine));
        Assert.Equal(("", "", ""), (desk.CustomerPhone, desk.CustomerName, desk.DeliveryAddressLine));
    }

    [Fact]
    public async Task A_new_customer_from_the_search_takes_the_typed_number()
    {
        var desk = await DeskAsync(new()); var till = await TillAsync(new());
        desk.CustomerSearchText = till.CustomerSearchText = "0109";

        desk.StartNewCustomerFromSearchCommand.Execute(null); till.StartNewCustomerFromSearchCommand.Execute(null);

        Assert.Equal(("0109", "0109"), (desk.CustomerPhone, till.CustomerPhone));
        Assert.False(desk.IsCustomerSearchOpen || till.IsCustomerSearchOpen);
    }

    [Fact]
    public async Task Restored_basket_keeps_its_details_in_the_bar()
    {
        var handler = new Handler();
        var till = await TillAsync(handler);
        till.Cart.Add(new Cashier.Models.CartLine { ProductId = "p", ProductName = "صنف", UnitPricePiastres = 10_000 });
        till.CustomerSearchText = Phone;
        await Until(() => till.CustomerId is not null && till.SelectedDeliveryService is not null);
        var line = till.DeliveryAddressLine;

        till.AddBasketCommand.Execute(null);
        Assert.Equal(("", ""), (till.CustomerSearchText, till.CustomerName));
        var searchesBefore = handler.Searches.Count;
        till.SwitchBasketCommand.Execute(till.Baskets[0]);
        await Task.Delay(400);

        Assert.Equal((Phone, "أحمد", line, Phone), (till.CustomerPhone, till.CustomerName, till.DeliveryAddressLine, till.CustomerSearchText));
        Assert.Equal(searchesBefore, handler.Searches.Count);
        Assert.False(till.IsCustomerSearchOpen);
        await Until(() => till.CustomerId is not null);   // its saved addresses come back as cards
        Assert.Equal(2, till.SavedAddressCards.Count);
        Assert.True(till.IsDeliveryReady);
    }
}
