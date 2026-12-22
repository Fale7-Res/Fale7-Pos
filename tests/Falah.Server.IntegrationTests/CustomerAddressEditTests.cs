namespace Falah.Server.IntegrationTests;

using System.Net;
using System.Net.Http.Json;
using Falah.Application.Customers;
using Falah.Application.Orders;
using Falah.Application.Shifts;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// Owner, 2026-12-21: «مفيش مسح من العناوين المحفوظة ولا تعديل». An order taker corrects or removes one saved address; the
/// orders already sent to it keep it, and who did it is on record.
/// </summary>
public class CustomerAddressEditTests : IAsyncLifetime
{
    private const string Phone = "01012345678";
    private FalahApiFactory _factory = default!;
    private HttpClient _client = default!;
    private string _cashierId = default!;
    private CustomerDto _customer = default!;

    public async Task InitializeAsync()
    {
        _factory = new FalahApiFactory();
        _client = _factory.CreateAuthenticatedClient();
        _cashierId = await _factory.SeedUserAsync("كاشير الاختبار", "cashier", "pos", "shifts_open_own");
        await _factory.SeedOpenBusinessDayWithFundedMainAsync();
        await _factory.SeedDeliveryServiceAsync("svc-1", 2_000, "المعادي");
        await _factory.SeedDeliveryServiceAsync("svc-2", 3_000, "حلوان");
        await SaveAsync(Phone, "أحمد", "المعادي", "شارع 9", "13", "svc-1");
        _customer = await SaveAsync(Phone, "أحمد", "حلوان", "شارع راغب", null, "svc-2");
    }

    public Task DisposeAsync() { _factory.Dispose(); return Task.CompletedTask; }

    private async Task<CustomerDto> SaveAsync(string phone, string name, string area, string street, string? building, string service)
    {
        var response = await _client.PostAsJsonAsync("/api/customers/upsert", new UpsertCustomerRequest(phone, name, area, street, building, null, null, null, service, null));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CustomerDto>())!;
    }

    private CustomerAddressDto Saved(string street) => _customer.Addresses.Single(a => a.Street == street);
    private string Url(CustomerAddressDto address, string? customerId = null) => $"/api/customers/{customerId ?? _customer.Id}/addresses/{address.Id}";
    private static UpdateCustomerAddressRequest Edit(string area, string street, string? building = null, string? service = "svc-1", string? floor = null) =>
        new(area, street, building, floor, null, null, service);
    private async Task<CustomerDto> LookupAsync() => (await _client.GetFromJsonAsync<CustomerDto>($"/api/customers/lookup?phone={Phone}"))!;
    private Task<List<string>> AuditAsync(string start) =>
        _factory.QueryAsync(db => db.AuditEvents
            .Where(a => a.Category == "customer" && a.UserId == _cashierId && a.ReferenceId == _customer.Id && a.Action.StartsWith(start))
            .Select(a => a.Details).ToListAsync());

    [Fact]
    public async Task An_edit_changes_that_address_only_with_the_service_named_by_the_server()
    {
        var response = await _client.PutAsJsonAsync(Url(Saved("شارع 9")), Edit(" حلوان ", "شارع 9", "15", "svc-2", "3"));

        response.EnsureSuccessStatusCode();
        var after = await LookupAsync();
        Assert.Equal(2, after.Addresses.Count);
        var edited = after.Addresses.Single(a => a.Id == Saved("شارع 9").Id);
        Assert.Equal(("حلوان", "شارع 9", "15", "3", "svc-2", "حلوان"),
            (edited.Area, edited.Street, edited.Building, edited.Floor, edited.ServiceId, edited.ServiceName));
        Assert.Equal(Saved("شارع راغب"), after.Addresses.Single(a => a.Id == Saved("شارع راغب").Id));
        var audit = Assert.Single(await AuditAsync("تعديل عنوان محفوظ"));
        Assert.Contains("13", audit);
        Assert.Contains("15", audit);
    }

    [Fact]
    public async Task Repeating_an_edit_changes_and_records_nothing_more()
    {
        for (var i = 0; i < 2; i++) (await _client.PutAsJsonAsync(Url(Saved("شارع 9")), Edit("المعادي", "شارع 10"))).EnsureSuccessStatusCode();
        Assert.Single(await AuditAsync("تعديل عنوان محفوظ"));
        Assert.Equal(2, (await LookupAsync()).Addresses.Count);
    }

    [Fact]
    public async Task An_address_corrected_into_another_saved_one_leaves_one_of_them()
    {
        (await _client.PutAsJsonAsync(Url(Saved("شارع راغب")), Edit("المعادي", "شارع 9", "13"))).EnsureSuccessStatusCode();
        var left = Assert.Single((await LookupAsync()).Addresses);
        Assert.Equal(Saved("شارع راغب").Id, left.Id);
    }

    [Fact]
    public async Task A_deleted_address_is_gone_recorded_and_safe_to_delete_again()
    {
        var response = await _client.DeleteAsync(Url(Saved("شارع 9")));
        response.EnsureSuccessStatusCode();
        Assert.Single((await response.Content.ReadFromJsonAsync<CustomerDto>())!.Addresses);

        (await _client.DeleteAsync(Url(Saved("شارع 9")))).EnsureSuccessStatusCode();

        Assert.Equal("شارع راغب", Assert.Single((await LookupAsync()).Addresses).Street);
        Assert.Contains("شارع 9", Assert.Single(await AuditAsync("مسح عنوان محفوظ")));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await _client.PutAsJsonAsync(Url(Saved("شارع 9")), Edit("المعادي", "شارع 9"))).StatusCode);
    }

    [Fact]
    public async Task An_order_already_sent_keeps_its_address_after_an_edit_and_a_delete()
    {
        var kofta = await _factory.SeedProductAsync(10_000, "كفتة");
        var shift = (await (await _client.PostAsJsonAsync("/api/shifts/open",
            new OpenShiftRequest($"open-{Guid.NewGuid():N}", "صباحية", _cashierId, 50_000))).Content.ReadFromJsonAsync<OpenShiftResult>())!.ShiftId;
        (await _client.PostAsJsonAsync("/api/orders/checkout", new CheckoutOrderRequest(
            CheckoutRequestId: $"req-{Guid.NewGuid():N}", CashierId: _cashierId, ShiftId: shift, OrderType: "delivery", PaymentMethod: "cash",
            Items: new[] { new CheckoutItemRequest(kofta, null, 1, null, null) }, DiscountPiastres: 0, DeliveryFeePiastres: 2_000, CompAmountPiastres: 0,
            CompApprovalId: null, CompApproverUserId: null, CompReason: null, AmountPaidPiastres: 0, SplitPayments: null, WalletProvider: null,
            TableNumber: null, CustomerName: "أحمد", CustomerPhone: Phone, DeliveryAddress: null, DeliveryArea: "المعادي", BusinessDayId: null,
            DeliveryStreet: "شارع 9", DeliveryServiceId: "svc-1", DeliveryServiceName: "المعادي", CustomerPrintRoute: "Receipt"))).EnsureSuccessStatusCode();
        Task<string?> AddressOfOrder() => _factory.QueryAsync(db => db.Orders.Select(o => o.DeliveryAddress).SingleAsync());
        var before = await AddressOfOrder();
        Assert.Contains("شارع 9", before);

        (await _client.PutAsJsonAsync(Url(Saved("شارع 9")), Edit("حلوان", "شارع تاني"))).EnsureSuccessStatusCode();
        (await _client.DeleteAsync(Url(Saved("شارع 9")))).EnsureSuccessStatusCode();

        Assert.Equal(before, await AddressOfOrder());
    }

    [Theory]
    [InlineData("", "شارع 9", "svc-1")]
    [InlineData("المعادي", "  ", "svc-1")]
    [InlineData("المعادي", "شارع 9", "no-such-service")]
    public async Task An_incomplete_edit_is_refused_and_changes_nothing(string area, string street, string service)
    {
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await _client.PutAsJsonAsync(Url(Saved("شارع 9")), Edit(area, street, "99", service))).StatusCode);
        Assert.Equal("13", (await LookupAsync()).Addresses.Single(a => a.Id == Saved("شارع 9").Id).Building);
    }

    [Fact]
    public async Task An_address_is_reached_only_through_its_own_customer()
    {
        var mona = await SaveAsync("01198765432", "منى", "حلوان", "شارع منى", null, "svc-2");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await _client.PutAsJsonAsync(Url(Saved("شارع 9"), mona.Id), Edit("حلوان", "مسروق"))).StatusCode);
        await _client.DeleteAsync(Url(Saved("شارع 9"), mona.Id));

        Assert.Contains((await LookupAsync()).Addresses, a => a.Id == Saved("شارع 9").Id && a.Street == "شارع 9");
    }

    [Fact]
    // The server refuses a missing permission with 422 and its Arabic message (RequireAnyPermission), no session with 401.
    public async Task Nobody_without_the_order_taking_permission_edits_or_deletes()
    {
        var outsider = await _factory.SeedUserAsync("مخزن", "stock", "inventory_view");
        var asOutsider = _factory.CreateClient();
        asOutsider.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _factory.TokenFor(outsider));
        foreach (var (client, expected) in new[] { (asOutsider, HttpStatusCode.UnprocessableEntity), (_factory.CreateClient(), HttpStatusCode.Unauthorized) })
        {
            Assert.Equal(expected, (await client.PutAsJsonAsync(Url(Saved("شارع 9")), Edit("حلوان", "x"))).StatusCode);
            Assert.Equal(expected, (await client.DeleteAsync(Url(Saved("شارع 9")))).StatusCode);
        }
        Assert.Equal(2, (await LookupAsync()).Addresses.Count);
    }
}
