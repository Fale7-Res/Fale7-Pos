namespace Falah.Client.Tests;

using System.Net;
using System.Text;
using System.Text.Json;
using Falah.Application.Customers;
using Falah.Application.Menu;
using Falah.Client.CallCenterWinUI.ViewModels;
using CallCenterServices = Falah.Client.CallCenterWinUI.Services;
using Xunit;

/// <summary>
/// Owner, 2026-12-11. (1) «عميل جديد» only when the server says the phone is not known (404) - a lookup that failed must not
/// read as a new customer, or the operator types the address again and thinks the saved ones are gone. (2) «كرّر آخر أوردر»:
/// a known caller's last order goes back in the cart with one tap, at today's menu prices.
/// </summary>
public class CallCenterCustomerHistoryTests
{
    private const string Phone = "01012345678";

    private sealed class Server : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Lookup { get; set; } = _ => new(HttpStatusCode.NotFound);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            request.RequestUri!.AbsolutePath == "/api/customers/lookup"
                ? Task.FromResult(Lookup(request))
                : throw new HttpRequestException("not part of this test");
    }

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web)), Encoding.UTF8, "application/json"),
    };

    private static CallCenterViewModel ViewModel(Server server)
    {
        var session = new CallCenterServices.AppSession(new CallCenterServices.ApiClient(new HttpClient(server) { BaseAddress = new Uri("http://fixture.invalid") }));
        var vm = new CallCenterViewModel(session, new());
        // The backing field, so the lookup runs once, explicitly, rather than as the phone box's fire-and-forget task.
        typeof(CallCenterViewModel).GetField("_customerPhone", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(vm, Phone);
        return vm;
    }

    private static CustomerDto Customer(CustomerHistoryDto? history) =>
        new("cus-1", Phone, "أحمد", Array.Empty<CustomerAddressDto>(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, History: history);

    [Fact]
    public async Task An_unknown_phone_is_a_new_customer()
    {
        var vm = ViewModel(new Server());
        await vm.LookupCustomerCommand.ExecuteAsync(null);
        Assert.Equal(CallCenterViewModel.NewCustomerNote, vm.CustomerLookupNote);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task A_lookup_the_server_did_not_answer_is_not_called_a_new_customer(HttpStatusCode status)
    {
        var vm = ViewModel(new Server { Lookup = _ => new HttpResponseMessage(status) });
        await vm.LookupCustomerCommand.ExecuteAsync(null);
        Assert.NotEqual(CallCenterViewModel.NewCustomerNote, vm.CustomerLookupNote);
        Assert.Contains("تعذر البحث", vm.CustomerLookupNote);
        Assert.True(vm.CustomerLookupFailed);
    }

    [Fact]
    public async Task A_lookup_that_never_reached_the_server_is_not_called_a_new_customer()
    {
        var vm = ViewModel(new Server { Lookup = _ => throw new HttpRequestException("network down") });
        await vm.LookupCustomerCommand.ExecuteAsync(null);
        Assert.Contains("تعذر البحث", vm.CustomerLookupNote);
        Assert.True(vm.CustomerLookupFailed);
    }

    [Fact]
    public async Task A_known_caller_is_told_with_their_order_count_and_can_repeat_the_last_order_at_todays_prices()
    {
        var history = new CustomerHistoryDto(5, new DateTimeOffset(2026, 12, 10, 18, 0, 0, TimeSpan.Zero), "د25", new[]
        {
            new CustomerOrderLineDto("kofta", "v-big", "كفتة", "كبير", 2, "حار"),
            new CustomerOrderLineDto("pepsi", null, "بيبسي", null, 1, null),
            new CustomerOrderLineDto("gone", null, "صنف اتشال", null, 1, null),
            new CustomerOrderLineDto("off", null, "صنف واقف", null, 1, null),
        });
        var vm = ViewModel(new Server { Lookup = _ => Json(Customer(history)) });
        vm.Categories.Add(new MenuCategoryDto("c1", "الكل", null, new[]
        {
            new MenuProductDto("kofta", "كفتة", 10_000, true, true, new[] { new MenuVariantDto("v-small", "صغير", 9_000), new MenuVariantDto("v-big", "كبير", 15_000) },
                Array.Empty<MenuOfferDto>(), "Charcoal"),
            new MenuProductDto("pepsi", "بيبسي", 2_500, false, true, Array.Empty<MenuVariantDto>(), Array.Empty<MenuOfferDto>(), null),
            new MenuProductDto("off", "صنف واقف", 1_000, false, false, Array.Empty<MenuVariantDto>(), Array.Empty<MenuOfferDto>(), null),
        }));

        await vm.LookupCustomerCommand.ExecuteAsync(null);

        Assert.Contains("5 أوردر", vm.CustomerLookupNote);
        Assert.True(vm.CanRepeatLastOrder);

        vm.RepeatLastOrderCommand.Execute(null);

        Assert.Equal(2, vm.Cart.Count);
        var kofta = Assert.Single(vm.Cart, l => l.ProductId == "kofta");
        Assert.Equal(("v-big", 2, "حار", 15_000L), (kofta.VariantId, kofta.Quantity, kofta.Notes, kofta.UnitPricePiastres));   // today's price
        Assert.Equal(2_500, Assert.Single(vm.Cart, l => l.ProductId == "pepsi").UnitPricePiastres);
        Assert.Equal(32_500, vm.CartSubtotalPiastres);
        // What could not be added is named, so the operator tells the caller.
        Assert.Contains("صنف اتشال", vm.RepeatOrderNote);
        Assert.Contains("صنف واقف", vm.RepeatOrderNote);
    }

    [Fact]
    public async Task A_caller_with_no_earlier_order_has_nothing_to_repeat()
    {
        var vm = ViewModel(new Server { Lookup = _ => Json(Customer(new CustomerHistoryDto(0, null, null, Array.Empty<CustomerOrderLineDto>()))) });
        await vm.LookupCustomerCommand.ExecuteAsync(null);
        Assert.False(vm.CanRepeatLastOrder);
        Assert.False(vm.RepeatLastOrderCommand.CanExecute(null) && vm.CanRepeatLastOrder);
    }
}
