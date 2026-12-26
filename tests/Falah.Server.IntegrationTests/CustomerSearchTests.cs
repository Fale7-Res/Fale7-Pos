namespace Falah.Server.IntegrationTests;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Falah.Application.Customers;
using Xunit;

/// <summary>
/// Owner, 2026-12-25 (the customer bar): one search box for the order taker - digits search phones, letters search names
/// and streets - one row per saved address, the most recently used first, at most 8. Read only, for whoever may read
/// customers (pos or delivery_manage); hidden customers only for the owner, as the phone lookup.
/// </summary>
public class CustomerSearchTests : IAsyncLifetime
{
    private FalahApiFactory _factory = default!;
    private string _ownerId = default!;
    private HttpClient _owner = default!;
    private HttpClient _cashier = default!;

    public async Task InitializeAsync()
    {
        _factory = new FalahApiFactory();
        _ownerId = await _factory.SeedUserAsync("المالك", "owner", "all");
        _owner = As(_ownerId);
        _cashier = As(await _factory.SeedUserAsync("كاشير", "cashier", "pos"));
        await _factory.SeedDeliveryServiceAsync("svc-nasr", 3_000, "مدينة نصر");
    }

    public Task DisposeAsync() { _factory.Dispose(); return Task.CompletedTask; }

    private HttpClient As(string userId)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.TokenFor(userId));
        return client;
    }

    private async Task<CustomerDto> SaveAsync(string phone, string name, string? street, string? building = null)
    {
        var response = await _cashier.PostAsJsonAsync("/api/customers/upsert",
            new UpsertCustomerRequest(phone, name, street is null ? null : "مدينة نصر", street, building, null, null, null,
                street is null ? null : "svc-nasr", null));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CustomerDto>())!;
    }

    private async Task<List<CustomerSearchRowDto>> SearchAsync(string q, HttpClient? client = null)
    {
        var response = await (client ?? _cashier).GetAsync($"/api/customers/search?q={Uri.EscapeDataString(q)}");
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<List<CustomerSearchRowDto>>())!;
    }

    // Review 2026-12-26: the stations treat «0101-234» as a phone; the server searched it as a name and found nobody.
    [Theory]
    [InlineData("0101-234")]
    [InlineData("0101 234 5678")]
    [InlineData("+01012345678")]
    public async Task A_phone_written_with_dashes_spaces_or_a_plus_searches_phones(string q)
    {
        await SaveAsync("01012345678", "أحمد", "عباس العقاد", "12");

        var row = Assert.Single(await SearchAsync(q));
        Assert.Equal("01012345678", row.Phone);
    }

    [Fact]
    public async Task Digits_search_phones_from_three_digits()
    {
        await SaveAsync("01012345678", "أحمد", "عباس العقاد", "12");
        await Task.Delay(20);
        await SaveAsync("01012345678", "أحمد", "مكرم عبيد", "5");
        await SaveAsync("01099998888", "محمود", "شارع النصر");

        var rows = await SearchAsync("010123");

        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal(("01012345678", "أحمد"), (r.Phone, r.Name)));
        Assert.Contains("مكرم عبيد", rows[0].AddressLine);   // used last
        Assert.Contains("عباس العقاد", rows[1].AddressLine);
        Assert.Equal(("svc-nasr", "مدينة نصر"), (rows[0].ServiceId, rows[0].ServiceName));
        Assert.NotNull(rows[0].AddressId);

        Assert.Empty(await SearchAsync("01"));
        Assert.Equal(3, (await SearchAsync("010")).Count);
    }

    [Fact]
    public async Task Letters_search_names_and_streets()
    {
        await SaveAsync("01012345678", "أحمد", "عباس العقاد", "عمارة 12");
        await SaveAsync("01099998888", "محمود", "شارع النصر");

        Assert.Equal("01012345678", Assert.Single(await SearchAsync("أحمد")).Phone);
        Assert.Equal("01012345678", Assert.Single(await SearchAsync("العقاد")).Phone);
        Assert.Equal("01099998888", Assert.Single(await SearchAsync("النصر")).Phone);
        Assert.Equal("01012345678", Assert.Single(await SearchAsync("احمد")).Phone);   // أ/ا alike, as the address keys
        Assert.Empty(await SearchAsync("ز"));
    }

    [Fact]
    public async Task A_customer_without_an_address_is_one_row_without_address()
    {
        await SaveAsync("01055554444", "سامي", null);

        var row = Assert.Single(await SearchAsync("سامي"));
        Assert.Equal(("01055554444", (string?)null, (string?)null, (string?)null), (row.Phone, row.AddressId, row.AddressLine, row.ServiceId));
    }

    [Fact]
    public async Task At_most_eight_rows()
    {
        for (var i = 0; i < 10; i++) await SaveAsync($"0101111110{i}", $"عميل {i}", "عباس العقاد");

        Assert.Equal(8, (await SearchAsync("0101111")).Count);
    }

    [Fact]
    public async Task Hidden_customers_only_for_the_owner()
    {
        var customer = await SaveAsync("01077777777", "مخفي", "عباس العقاد");
        (await _owner.PostAsJsonAsync($"/api/customers/{customer.Id}/hide", new HideCustomerRequest(customer.Id, _ownerId))).EnsureSuccessStatusCode();

        Assert.Empty(await SearchAsync("0107777"));
        Assert.Single(await SearchAsync("0107777", _owner));
    }

    [Fact]
    public async Task Search_needs_pos_or_delivery_manage()
    {
        var nobody = As(await _factory.SeedUserAsync("مخزن", "storekeeper", "inventory_manage"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await nobody.GetAsync("/api/customers/search?q=010")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.CreateClient().GetAsync("/api/customers/search?q=010")).StatusCode);
        var dispatcher = As(await _factory.SeedUserAsync("مشرف توصيل", "supervisor", "delivery_manage"));
        Assert.Equal(HttpStatusCode.OK, (await dispatcher.GetAsync("/api/customers/search?q=010")).StatusCode);
    }
}
