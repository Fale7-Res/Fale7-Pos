using System.Net;
using System.Text;
using System.Text.Json;
using Falah.Application.Customers;
using Falah.Client.CashierWinUI.Services;
using Falah.Client.CashierWinUI.ViewModels;
using Xunit;

namespace Falah.Client.Tests;

/// <summary>Owner, 2026-12-22: the owner's address cleanup on the customers page - each customer's saved addresses that
/// look like one place written twice, side by side; «خلّي ده» keeps one and folds the rest into it after a second press.
/// Staff never see it, and nothing is merged without the owner pressing.</summary>
public sealed class AddressCleanupViewModelTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static CustomerAddressDto Address(string id, string street, int daysAgo) =>
        new(id, "مدينة نصر", street, "12", null, null, null, "svc-nasr", "مدينة نصر", DateTimeOffset.UtcNow.AddDays(-90), DateTimeOffset.UtcNow.AddDays(-daysAgo));

    private sealed class Handler : HttpMessageHandler
    {
        public readonly List<string> Calls = new();
        public MergeCustomerAddressesRequest? Merge;
        public bool Refuse;
        public List<DuplicateAddressGroupDto> Groups = new()
        {
            new("cus-1", "أحمد", "01011111111", new[] { Address("a1", "عباس العقاد", 1), Address("a2", "عباس العقااد", 9) }),
            new("cus-2", "منى", "01022222222", new[] { Address("b1", "ورقة", 2), Address("b2", "ورقه", 4) }),
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add($"{request.Method} {path}");
            if (path == "/api/customers/duplicate-addresses") return Json(Groups);
            if (path == "/api/customers/cus-1/addresses/merge")
            {
                if (Refuse) return new(HttpStatusCode.UnprocessableEntity) { Content = new StringContent("{\"error\":\"تنظيف العناوين متاح للمالك فقط.\"}", Encoding.UTF8, "application/json") };
                Merge = JsonSerializer.Deserialize<MergeCustomerAddressesRequest>(await request.Content!.ReadAsStringAsync(ct), Web);
                Groups.RemoveAt(0);
                return Json(new CustomerDto("cus-1", "01011111111", "أحمد", new[] { Address("a2", "عباس العقااد", 1) }, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(object value) =>
            new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value, Web), Encoding.UTF8, "application/json") };
    }

    private static CustomersViewModel Screen(Handler handler, params string[] permissions) =>
        new(new AppSession(new ApiClient(new HttpClient(handler) { BaseAddress = new Uri("http://fixture.invalid") }))
            { CurrentUser = new("actor", "اختبار", "owner", permissions) });

    [Fact]
    public async Task The_owner_sees_each_customers_look_alike_addresses_side_by_side()
    {
        var vm = Screen(new Handler(), "all");

        await vm.LoadDuplicateAddressesCommand.ExecuteAsync(null);

        Assert.Equal(new[] { "أحمد - 01011111111", "منى - 01022222222" }, vm.DuplicateGroups.Select(g => g.Title));
        Assert.Equal(new[] { "a1", "a2" }, vm.DuplicateGroups[0].Rows.Select(r => r.Address.Id));
        Assert.Contains("عباس العقااد", vm.DuplicateGroups[0].Rows[1].Text);
        Assert.Equal("2 عميل عندهم عناوين شبه بعض.", vm.CleanupMessage);
    }

    [Fact]
    public async Task Keeping_one_asks_once_more_then_folds_the_rest_into_it()
    {
        var handler = new Handler();
        var vm = Screen(handler, "all");
        await vm.LoadDuplicateAddressesCommand.ExecuteAsync(null);

        var row = vm.DuplicateGroups[0].Rows[1];
        vm.AskKeepAddressCommand.Execute(row);
        Assert.Null(handler.Merge);
        Assert.True(vm.DuplicateGroups[0].Rows[1].IsConfirming);
        await vm.ConfirmKeepAddressCommand.ExecuteAsync(vm.DuplicateGroups[0].Rows[1]);

        Assert.Equal("a2", handler.Merge!.KeepAddressId);
        Assert.Equal(new[] { "a1" }, handler.Merge.MergeAddressIds);
        Assert.Equal(new[] { "منى - 01022222222" }, vm.DuplicateGroups.Select(g => g.Title));
        Assert.Equal("اتدمجت عناوين أحمد في عنوان واحد.", vm.CleanupMessage);
    }

    [Fact]
    public async Task A_refused_merge_leaves_the_addresses_and_says_why()
    {
        var vm = Screen(new Handler { Refuse = true }, "all");
        await vm.LoadDuplicateAddressesCommand.ExecuteAsync(null);

        vm.AskKeepAddressCommand.Execute(vm.DuplicateGroups[0].Rows[0]);
        await vm.ConfirmKeepAddressCommand.ExecuteAsync(vm.DuplicateGroups[0].Rows[0]);

        Assert.Equal(2, vm.DuplicateGroups.Count);
        Assert.Equal("تنظيف العناوين متاح للمالك فقط.", vm.CleanupError);
    }

    [Fact]
    public async Task Staff_never_load_or_merge()
    {
        var handler = new Handler();
        var vm = Screen(handler, "pos");

        await vm.LoadDuplicateAddressesCommand.ExecuteAsync(null);

        Assert.False(vm.CanCleanAddresses);
        Assert.Empty(handler.Calls);
        Assert.Empty(vm.DuplicateGroups);
    }
}
