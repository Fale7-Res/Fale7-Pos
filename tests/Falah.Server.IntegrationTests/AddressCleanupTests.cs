namespace Falah.Server.IntegrationTests;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Falah.Application.Customers;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// Owner, 2026-12-22: «ميكانيزم يظبط العناوين ويصححها». A saved address is stored cleaned (spacing, digits, a part's own label
/// word), two spellings of one address are saved once, the order takers get the streets and services already used to offer
/// one-tap suggestions, and only the owner sees and merges a customer's addresses that look like one place written twice.
/// </summary>
public class AddressCleanupTests : IAsyncLifetime
{
    private FalahApiFactory _factory = default!;
    private string _ownerId = default!;
    private string _cashierId = default!;
    private HttpClient _owner = default!;
    private HttpClient _cashier = default!;

    public async Task InitializeAsync()
    {
        _factory = new FalahApiFactory();
        _ownerId = await _factory.SeedUserAsync("المالك", "owner", "all");
        _cashierId = await _factory.SeedUserAsync("كاشير", "cashier", "pos");
        _owner = As(_ownerId);
        _cashier = As(_cashierId);
        await _factory.SeedDeliveryServiceAsync("svc-nasr", 3_000, "مدينة نصر");
        await _factory.SeedDeliveryServiceAsync("svc-near", 2_000, "قريب");
    }

    public Task DisposeAsync() { _factory.Dispose(); return Task.CompletedTask; }

    private HttpClient As(string userId)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.TokenFor(userId));
        return client;
    }

    private async Task<CustomerDto> SaveAsync(string phone, string area, string street, string? building = null, string? floor = null,
        string? apartment = null, string? service = "svc-nasr")
    {
        var response = await _cashier.PostAsJsonAsync("/api/customers/upsert",
            new UpsertCustomerRequest(phone, "عميل", area, street, building, floor, apartment, null, service, null));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CustomerDto>())!;
    }

    [Fact]
    public async Task A_saved_address_is_stored_cleaned()
    {
        var saved = await SaveAsync("01011111111", "  مدينة   نصر ", "عباس   العقاد", "عمارة ١٣", "الدور 3", "شقه 4");

        var address = Assert.Single(saved.Addresses);
        Assert.Equal(("مدينة نصر", "عباس العقاد", "13", "3", "4"), (address.Area, address.Street, address.Building, address.Floor, address.Apartment));
    }

    [Fact]
    public async Task The_same_address_spelled_another_way_is_saved_once()
    {
        await SaveAsync("01011111111", "مدينة نصر", "شارع ورقة", "عمارة 13", "1", "4");
        var again = await SaveAsync("01011111111", "مدينه  نصر", "ش ورقه", "١٣", "دور 1", "شقة 4", "svc-near");

        var address = Assert.Single(again.Addresses);
        Assert.Equal(("مدينة نصر", "شارع ورقة", "13", "svc-near"), (address.Area, address.Street, address.Building, address.ServiceId));
    }

    [Fact]
    public async Task Order_takers_get_the_streets_and_services_already_used_counted_once_per_spelling_key()
    {
        await SaveAsync("01011111111", "مدينة نصر", "عباس العقاد", "1");
        await SaveAsync("01022222222", "مدينه نصر", "عباس  العقاد،", "2");
        await SaveAsync("01033333333", "مدينة نصر", "عباس العقاد", "3", service: "svc-near");
        var hidden = await SaveAsync("01044444444", "مدينة نصر", "عباس العقاد", "4");
        (await _owner.PostAsJsonAsync($"/api/customers/{hidden.Id}/hide", new HideCustomerRequest(hidden.Id, _ownerId))).EnsureSuccessStatusCode();

        var hints = (await _cashier.GetFromJsonAsync<List<AddressHintDto>>("/api/customers/address-hints"))!;

        Assert.Equal(2, hints.Count);
        Assert.Contains(new AddressHintDto("مدينة نصر", "عباس العقاد", "svc-nasr", 2), hints);
        Assert.Contains(new AddressHintDto("مدينة نصر", "عباس العقاد", "svc-near", 1), hints);
    }

    [Fact]
    public async Task Only_the_owner_sees_a_customers_addresses_that_look_like_one_place()
    {
        await SaveAsync("01011111111", "مدينة نصر", "عباس العقاد", "12");
        var customer = await SaveAsync("01011111111", "مدينة نصر", "عباس العقااد", "12");
        await SaveAsync("01011111111", "مدينة نصر", "مكرم عبيد", "5");
        await SaveAsync("01022222222", "مدينة نصر", "عباس العقاد", "12");   // another customer, one address: nothing to merge

        var groups = (await _owner.GetFromJsonAsync<List<DuplicateAddressGroupDto>>("/api/customers/duplicate-addresses"))!;

        var group = Assert.Single(groups);
        Assert.Equal((customer.Id, "01011111111"), (group.CustomerId, group.Phone));
        Assert.Equal(new[] { "عباس العقاد", "عباس العقااد" }.Order(StringComparer.Ordinal), group.Addresses.Select(a => a.Street).Order(StringComparer.Ordinal));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await _cashier.GetAsync("/api/customers/duplicate-addresses")).StatusCode);
    }

    [Fact]
    public async Task The_owner_merges_twins_into_the_address_they_keep_once_and_on_record()
    {
        await SaveAsync("01011111111", "مدينة نصر", "عباس العقاد", "12", service: null);
        var customer = await SaveAsync("01011111111", "مدينة نصر", "عباس العقااد", "12", "1");
        var keep = customer.Addresses.Single(a => a.Street == "عباس العقاد");
        var twin = customer.Addresses.Single(a => a.Street == "عباس العقااد");
        var request = new MergeCustomerAddressesRequest(keep.Id, new[] { twin.Id });

        for (var i = 0; i < 2; i++)
        {
            var response = await _owner.PostAsJsonAsync($"/api/customers/{customer.Id}/addresses/merge", request);
            response.EnsureSuccessStatusCode();
        }

        var after = (await _cashier.GetFromJsonAsync<CustomerDto>($"/api/customers/{customer.Id}"))!;
        var kept = Assert.Single(after.Addresses);
        Assert.Equal((keep.Id, "عباس العقاد", "1", "svc-nasr", twin.LastUsedAtUtc),
            (kept.Id, kept.Street, kept.Floor, kept.ServiceId, kept.LastUsedAtUtc));
        var audit = await _factory.QueryAsync(db => db.AuditEvents
            .Where(a => a.Category == "customer" && a.UserId == _ownerId && a.ReferenceId == customer.Id && a.Action.StartsWith("دمج عناوين"))
            .Select(a => a.Details).ToListAsync());
        Assert.Contains("العقااد", Assert.Single(audit));
    }

    /// <summary>Owner, 2026-12-25: any order taker merges look-alike addresses from the customer bar, on record with who did it
    /// (before: owner only). The list of every customer's look-alikes stays the owner's.</summary>
    [Fact]
    public async Task A_cashier_can_merge_a_customers_look_alike_addresses()
    {
        await SaveAsync("01011111111", "مدينة نصر", "عباس العقاد", "12");
        var customer = await SaveAsync("01011111111", "مدينة نصر", "عباس العقااد", "12");
        var keep = customer.Addresses.Single(a => a.Street == "عباس العقاد");
        var twin = customer.Addresses.Single(a => a.Street == "عباس العقااد");

        var response = await _cashier.PostAsJsonAsync($"/api/customers/{customer.Id}/addresses/merge", new MergeCustomerAddressesRequest(keep.Id, new[] { twin.Id }));

        response.EnsureSuccessStatusCode();
        Assert.Equal(keep.Id, Assert.Single((await response.Content.ReadFromJsonAsync<CustomerDto>())!.Addresses).Id);
        var audit = await _factory.QueryAsync(db => db.AuditEvents
            .Where(a => a.Category == "customer" && a.UserId == _cashierId && a.ReferenceId == customer.Id && a.Action.StartsWith("دمج عناوين محفوظة للعميل"))
            .CountAsync());
        Assert.Equal(1, audit);
    }

    [Fact]
    public async Task Merging_needs_pos_or_delivery_manage()
    {
        await SaveAsync("01011111111", "مدينة نصر", "عباس العقاد", "12");
        var customer = await SaveAsync("01011111111", "مدينة نصر", "عباس العقااد", "12");
        var ids = customer.Addresses.Select(a => a.Id).ToArray();
        var storekeeper = As(await _factory.SeedUserAsync("مخزن", "storekeeper", "inventory_manage"));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await storekeeper.PostAsJsonAsync($"/api/customers/{customer.Id}/addresses/merge",
            new MergeCustomerAddressesRequest(ids[0], new[] { ids[1] }))).StatusCode);
        Assert.Equal(2, (await _cashier.GetFromJsonAsync<CustomerDto>($"/api/customers/{customer.Id}"))!.Addresses.Count);
    }

    [Fact]
    public async Task Merging_is_refused_for_an_address_that_is_not_there()
    {
        await SaveAsync("01011111111", "مدينة نصر", "عباس العقاد", "12");
        var customer = await SaveAsync("01011111111", "مدينة نصر", "عباس العقااد", "12");
        var ids = customer.Addresses.Select(a => a.Id).ToArray();
        var url = $"/api/customers/{customer.Id}/addresses/merge";

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await _owner.PostAsJsonAsync(url, new MergeCustomerAddressesRequest("addr-gone", new[] { ids[1] }))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.CreateClient().PostAsJsonAsync(url, new MergeCustomerAddressesRequest(ids[0], new[] { ids[1] }))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.CreateClient().GetAsync("/api/customers/address-hints")).StatusCode);
        Assert.Equal(2, (await _cashier.GetFromJsonAsync<CustomerDto>($"/api/customers/{customer.Id}"))!.Addresses.Count);
    }
}
