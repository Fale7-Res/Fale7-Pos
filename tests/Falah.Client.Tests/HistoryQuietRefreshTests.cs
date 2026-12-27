using System.Collections;
using System.Collections.Specialized;
using System.Net;
using System.Text;
using System.Text.Json;
using Falah.Application.Orders;
using Falah.Application.Reports;
using Falah.Application.Users;
using Xunit;
using Cashier = Falah.Client.CashierWinUI;
using CallCenter = Falah.Client.CallCenterWinUI;

namespace Falah.Client.Tests;

/// <summary>Owner, 2026-12-27: «نخلي الداتا تتحدث دائما تلقائيا بدون ui reload». The order history (both stations) and the owner
/// dashboard are read again every minute without the loading state: the same answer changes nothing on screen, and a changed
/// answer replaces only the row or card that changed.</summary>
public sealed class HistoryQuietRefreshTests
{
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(send(request));
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static HttpResponseMessage Json(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value, Web), Encoding.UTF8, "application/json") };

    private static HttpClient Server(Func<HttpRequestMessage, object> answer) => new(new Handler(r => Json(answer(r))))
    { BaseAddress = new Uri("http://fixture.invalid") };

    private static readonly UserSummaryDto Owner = new("u", "المالك", "owner", new[] { "all" });

    private static OrderDetailsDto Order(string id, long total) => new(
        id, id, 1, "pickup", "cash", Array.Empty<OrderItemDto>(), total, 0, 0,
        total, total, 0, "completed", true,
        null, 0, DateTimeOffset.UnixEpoch, "u",
        null, null, null, null,
        null, null, null, null,
        null, null, null, null,
        0, 0, "s");

    private static List<NotifyCollectionChangedEventArgs> Watch(params INotifyCollectionChanged[] lists)
    {
        var events = new List<NotifyCollectionChangedEventArgs>();
        foreach (var list in lists) list.CollectionChanged += (_, e) => events.Add(e);
        return events;
    }

    // ---------------- order history ----------------

    private static async Task<Cashier.ViewModels.OrdersViewModel> TillOrdersAsync(Func<OrderDetailsDto[]> orders)
    {
        var session = new Cashier.Services.AppSession(new Cashier.Services.ApiClient(Server(_ => orders()))) { CurrentUser = Owner };
        var vm = new Cashier.ViewModels.OrdersViewModel(session);
        await vm.LoadAsync();
        return vm;
    }

    private static async Task<CallCenter.ViewModels.OrdersViewModel> DeskOrdersAsync(Func<OrderDetailsDto[]> orders)
    {
        var session = new CallCenter.Services.AppSession(new CallCenter.Services.ApiClient(Server(_ => orders()))) { CurrentUser = Owner };
        var vm = new CallCenter.ViewModels.OrdersViewModel(session);
        await vm.LoadAsync();
        return vm;
    }

    [Fact]
    public async Task Till_the_same_orders_leave_the_list_as_it_is_without_a_loading_state()
    {
        var vm = await TillOrdersAsync(() => new[] { Order("o1", 100), Order("o2", 200) });
        var rows = vm.Orders.ToList();
        var events = Watch(vm.Orders);
        var loading = 0;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.IsLoading)) loading++; };

        await vm.RefreshQuietlyAsync();

        Assert.Empty(events);
        Assert.Equal(0, loading);
        Assert.Equal(rows, vm.Orders);
    }

    [Fact]
    public async Task Till_a_changed_order_replaces_only_its_own_row_and_the_open_details_follow_it()
    {
        long second = 200;
        var vm = await TillOrdersAsync(() => new[] { Order("o1", 100), Order("o2", second) });
        var first = vm.Orders[0];
        vm.SelectedOrder = vm.Orders[1];
        var events = Watch(vm.Orders);

        second = 250;
        await vm.RefreshQuietlyAsync();

        Assert.Same(first, vm.Orders[0]);
        Assert.Equal(250, vm.Orders[1].TotalPiastres);
        Assert.Equal(2, vm.Orders.Count);
        Assert.All(events, e => Assert.NotEqual(NotifyCollectionChangedAction.Reset, e.Action));
        Assert.Same(vm.Orders[1], vm.SelectedOrder);
    }

    [Fact]
    public async Task Till_a_failed_reading_keeps_the_list_and_shows_no_error()
    {
        var fail = false;
        var session = new Cashier.Services.AppSession(new Cashier.Services.ApiClient(new HttpClient(new Handler(_ =>
            fail ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Json(new[] { Order("o1", 100) })))
        { BaseAddress = new Uri("http://fixture.invalid") })) { CurrentUser = Owner };
        var vm = new Cashier.ViewModels.OrdersViewModel(session);
        await vm.LoadAsync();

        fail = true;
        await vm.RefreshQuietlyAsync();

        Assert.Single(vm.Orders);
        Assert.Null(vm.LoadError);
    }

    [Fact]
    public async Task Call_center_the_same_orders_leave_the_list_as_it_is_and_a_changed_one_replaces_only_its_row()
    {
        long second = 200;
        var vm = await DeskOrdersAsync(() => new[] { Order("o1", 100), Order("o2", second) });
        var first = vm.Orders[0];
        var events = Watch(vm.Orders);

        await vm.RefreshQuietlyAsync();
        Assert.Empty(events);

        second = 250;
        await vm.RefreshQuietlyAsync();
        Assert.Same(first, vm.Orders[0]);
        Assert.Equal(250, vm.Orders[1].TotalPiastres);
    }

    [Fact]
    public async Task Till_the_open_history_screen_is_read_again_by_the_minute_reading()
    {
        long total = 100;
        var http = new HttpClient(new Handler(r => r.RequestUri!.AbsolutePath == "/api/orders"
            ? Json(new[] { Order("o1", total) }) : new HttpResponseMessage(HttpStatusCode.Forbidden)))
        { BaseAddress = new Uri("http://fixture.invalid") };
        var session = new Cashier.Services.AppSession(new Cashier.Services.ApiClient(http)) { CurrentUser = Owner };
        var shell = new Cashier.ViewModels.ShellViewModel(session, new Cashier.ViewModels.HeaderViewModel(), startAt: "orders");
        var orders = Assert.IsType<Cashier.ViewModels.OrdersViewModel>(shell.CurrentPage);
        for (var i = 0; i < 100 && (orders.IsLoading || orders.Orders.Count == 0); i++) await Task.Delay(10);

        total = 250;
        await shell.RefreshPageQuietlyAsync();

        Assert.Equal(250, Assert.Single(orders.Orders).TotalPiastres);
    }

    // ---------------- owner dashboard ----------------

    /// <summary>A dashboard answer with every figure zero and every list empty; a test changes the one figure it is about.</summary>
    private static object Blank(Type type)
    {
        if (type == typeof(string)) return "";
        if (Nullable.GetUnderlyingType(type) is not null) return null!;
        if (type.IsValueType) return Activator.CreateInstance(type)!;
        if (type.IsArray) return Array.CreateInstance(type.GetElementType()!, 0);
        if (type.IsGenericType && typeof(IEnumerable).IsAssignableFrom(type))
            return Array.CreateInstance(type.GetGenericArguments()[0], 0);
        var ctor = type.GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
        return ctor.Invoke(ctor.GetParameters().Select(p => Blank(p.ParameterType)).ToArray());
    }

    private static async Task<Cashier.ViewModels.OwnerDashboardViewModel> DashboardAsync(Func<OwnerDashboardDto> answer)
    {
        var session = new Cashier.Services.AppSession(new Cashier.Services.ApiClient(Server(_ => answer()))) { CurrentUser = Owner };
        var vm = new Cashier.ViewModels.OwnerDashboardViewModel(session);
        await vm.LoadAsync();
        return vm;
    }

    [Fact]
    public async Task Dashboard_the_same_answer_changes_nothing_on_screen()
    {
        var blank = (OwnerDashboardDto)Blank(typeof(OwnerDashboardDto));
        var vm = await DashboardAsync(() => blank);
        Assert.NotEmpty(vm.Metrics);
        var events = Watch(vm.Metrics, vm.Attention, vm.VisibleAttention, vm.Split, vm.LowStockItems, vm.PrintRoutes);
        var loading = 0;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.IsLoading)) loading++; };

        await vm.RefreshQuietlyAsync();

        Assert.Empty(events);
        Assert.Equal(0, loading);
    }

    [Fact]
    public async Task Dashboard_a_changed_figure_replaces_only_its_own_card_and_keeps_the_card_list_open()
    {
        var blank = (OwnerDashboardDto)Blank(typeof(OwnerDashboardDto));
        var answer = blank;
        var vm = await DashboardAsync(() => answer);
        var before = vm.Metrics.ToList();
        vm.IsAttentionExpanded = true;
        var events = Watch(vm.Metrics);

        answer = blank with { Leakage = blank.Leakage with { ExpensesPiastres = 5_000 } };
        await vm.RefreshQuietlyAsync();

        Assert.Equal(before.Count, vm.Metrics.Count);
        var changed = Enumerable.Range(0, before.Count).Where(i => !ReferenceEquals(before[i], vm.Metrics[i])).ToList();
        Assert.Single(changed);
        Assert.Equal("المصروفات", vm.Metrics[changed[0]].Label);
        Assert.All(events, e => Assert.NotEqual(NotifyCollectionChangedAction.Reset, e.Action));
        Assert.True(vm.IsAttentionExpanded);
    }
}
