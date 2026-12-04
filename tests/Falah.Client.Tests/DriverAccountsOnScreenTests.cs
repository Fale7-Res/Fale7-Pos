using System.Net;
using System.Text;
using Falah.Application.Delivery;
using Falah.Application.Orders;
using Falah.Client.CashierWinUI.Services;
using Xunit;
using CallCenter = Falah.Client.CallCenterWinUI;
using CashierDelivery = Falah.Client.CashierWinUI.ViewModels.DeliveryViewModel;
using CallCenterDelivery = Falah.Client.CallCenterWinUI.ViewModels.DeliveryViewModel;

namespace Falah.Client.Tests;

/// <summary>
/// Restaurant, 2026-12-04: a driver holding only failed orders (no money) held the business day open, and no screen said
/// so - the till had lost the way into a driver's account and the desk's list showed bare names. Both queue screens now
/// name every driver whose account is still open, and a failed cash order does not read as paid.
/// </summary>
[Collection(RetainedRequestStorageCollection.Name)]
public sealed class DriverAccountsOnScreenTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "falah-accounts-" + Guid.NewGuid().ToString("N"));
    private readonly IRetainedRequestStore? _previous = RetainedRequestStorage.Current;
    private readonly CallCenter.Services.IRetainedRequestStore? _previousDesk = CallCenter.Services.RetainedRequestStorage.Current;

    public DriverAccountsOnScreenTests()
    {
        RetainedRequestStorage.Current = new FileRetainedRequestStore(_dir);
        CallCenter.Services.RetainedRequestStorage.Current = new CallCenter.Services.FileRetainedRequestStore(Path.Combine(_dir, "desk"));
    }

    public void Dispose()
    {
        RetainedRequestStorage.Current = _previous;
        CallCenter.Services.RetainedRequestStorage.Current = _previousDesk;
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(send(request));
    }

    // عثمان: four failed orders and no money. أبو: clear. متوقف: switched off while holding one still out. مرحل: a carried balance only.
    private const string AllDrivers = """
        [{"id":"d1","name":"عثمان","active":true,"unsettledOrders":4},
         {"id":"d2","name":"أبو حمزه","active":true},
         {"id":"d3","name":"متوقف","active":false,"unsettledOrders":1,"stillOutOrders":1},
         {"id":"d4","name":"مرحل","active":true,"carriedBalancePiastres":5000},
         {"id":"d5","name":"قديم","active":false}]
        """;

    private readonly List<string> _statisticsQueries = new();

    private static HttpClient Http(List<string>? statisticsQueries = null) => new(new Handler(r =>
    {
        var path = r.RequestUri!.AbsolutePath;
        if (path.EndsWith("/statistics")) statisticsQueries?.Add(r.RequestUri.Query);
        var body = path == "/api/delivery/drivers/all" ? AllDrivers
            : path.EndsWith("/account") ? """{"driverId":"d1","canSettle":true}"""
            : path.EndsWith("/statistics") ? """{"driverId":"d1","driverName":"عثمان","fromBusinessDate":"2026-12-03","toBusinessDate":"2026-12-03"}"""
            : "[]";
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    })) { BaseAddress = new Uri("http://fixture.invalid") };

    private static CashierDelivery Till() => new(new AppSession(new ApiClient(Http()))
    {
        CurrentUser = new("actor", "كاشير", "cashier", new[] { "pos", "delivery_manage" }), ShiftId = "shift",
    });

    private static CallCenterDelivery Desk() => new(new CallCenter.Services.AppSession(new CallCenter.Services.ApiClient(Http()))
    {
        CurrentUser = new("operator", "كول سنتر", "cashier", new[] { "pos", "delivery_manage" }),
    });

    [Fact]
    public async Task The_till_names_every_driver_whose_account_is_still_open()
    {
        var vm = Till();
        await vm.LoadAsync();

        Assert.True(vm.HasOpenDriverAccounts);
        Assert.Equal(new[] { "d1", "d3", "d4" }, vm.OpenDriverAccounts.Select(a => a.Driver.Id));
        Assert.Contains("4", vm.OpenDriverAccounts[0].OpenText);
        Assert.Contains("في الطريق", vm.OpenDriverAccounts[1].OpenText);
        Assert.Contains("50.00", vm.OpenDriverAccounts[2].OpenText);
        // The full list: every active driver, plus a switched-off one only while something is still open on him.
        Assert.Equal(new[] { "d1", "d2", "d3", "d4" }, vm.DriverAccounts.Select(a => a.Driver.Id));
        Assert.Null(vm.DriverAccounts[1].OpenText);
    }

    [Fact]
    public async Task The_call_center_names_every_driver_whose_account_is_still_open()
    {
        var vm = Desk();
        await vm.LoadAsync();

        Assert.True(vm.HasOpenDriverAccounts);
        Assert.Equal(new[] { "d1", "d3", "d4" }, vm.OpenDriverAccounts.Select(a => a.Driver.Id));
        Assert.Equal(new[] { "d1", "d2", "d3", "d4" }, vm.DriverAccounts.Select(a => a.Driver.Id));
    }

    [Fact]
    public async Task The_till_opens_a_drivers_account_from_the_list_of_drivers()
    {
        var vm = Till();
        await vm.LoadAsync();
        vm.OpenDriversListCommand.Execute(null);
        Assert.True(vm.IsDriversListOpen);

        await vm.OpenDriverAccountCommand.ExecuteAsync(vm.OpenDriverAccounts[0].Driver);

        Assert.False(vm.IsDriversListOpen);
        Assert.True(vm.IsDriverAccountOpen);
        Assert.Equal("عثمان", vm.AccountDriver!.Name);
    }

    /// <summary>Restaurant, 2026-12-04: "today" counted from midnight. The panel asks for the business day and says which
    /// date it shows.</summary>
    [Fact]
    public async Task A_drivers_figures_are_asked_by_business_day_and_say_their_date_on_both_screens()
    {
        var till = new CashierDelivery(new AppSession(new ApiClient(Http(_statisticsQueries)))
        {
            CurrentUser = new("actor", "كاشير", "cashier", new[] { "pos", "delivery_manage" }), ShiftId = "shift",
        });
        await till.LoadAsync();
        await till.OpenDriverAccountCommand.ExecuteAsync(till.OpenDriverAccounts[0].Driver);

        var desk = new CallCenterDelivery(new CallCenter.Services.AppSession(new CallCenter.Services.ApiClient(Http(_statisticsQueries)))
        {
            CurrentUser = new("operator", "كول سنتر", "cashier", new[] { "pos", "delivery_manage" }),
        });
        await desk.LoadAsync();
        await desk.OpenDriverAccountCommand.ExecuteAsync(desk.OpenDriverAccounts[0].Driver);

        Assert.NotEmpty(_statisticsQueries);
        Assert.All(_statisticsQueries, q => Assert.Equal("?period=day", q));
        Assert.Equal("يوم العمل", till.StatsPeriods[0].Label);
        Assert.Equal("يوم العمل", desk.StatsPeriods[0].Label);
        Assert.Equal("يوم العمل 2026-12-03", till.StatsDatesText);
        Assert.Equal("يوم العمل 2026-12-03", desk.StatsDatesText);

        _statisticsQueries.Clear();
        till.StatsFromDate = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        till.StatsToDate = new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);
        till.SelectedStatsPeriod = till.StatsPeriods[3];
        Assert.Equal("?period=custom&fromDate=2026-12-01&toDate=2026-12-02", _statisticsQueries[^1]);
    }

    [Fact]
    public void A_failed_cash_order_does_not_read_as_paid_on_either_screen()
    {
        var order = new QueueOrderDto("o", "د9", "delivery", "عميل", "0100", null, null, 12_000, "cash", "nothing_to_collect",
            "failed", "فشل التوصيل", null, null, false, false, true, "delivery-o", "Failed", "d1", "عثمان", 0, false, null,
            DateTimeOffset.UtcNow, null, null, null, false);

        Assert.Equal("مفيش فلوس على السواق", new CashierDelivery.QueueCard { Order = order }.PaymentLabel);
        Assert.Equal("مفيش فلوس على السواق", new CallCenterDelivery.QueueCard { Order = order }.PaymentLabel);
    }
}
