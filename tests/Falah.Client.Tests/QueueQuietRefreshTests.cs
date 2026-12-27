using System.Collections.Specialized;
using System.Net;
using System.Text;
using System.Text.Json;
using Falah.Application.Delivery;
using Falah.Application.Orders;
using Falah.Application.Users;
using Xunit;
using Cashier = Falah.Client.CashierWinUI;
using CallCenter = Falah.Client.CallCenterWinUI;

namespace Falah.Client.Tests;

/// <summary>Owner, 2026-12-26: «حل مشكلة الريلود المفاجئ» - the waiting list is still asked every 30 seconds, but the check no longer
/// covers the list with «جاري تحميل الطلبات» and no longer rebuilds it: the same answer changes nothing on screen, a changed order
/// replaces only its own card, and the minutes on a card still move. Both stations.</summary>
public sealed class QueueQuietRefreshTests
{
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request);
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static HttpResponseMessage Json(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value, Web), Encoding.UTF8, "application/json") };

    private static readonly DateTimeOffset Taken = DateTimeOffset.UtcNow.AddMinutes(-5);

    private static QueueOrderDto Q(string id, string stage, string? driver = null) =>
        new(id, "#" + id, "delivery", "عميل " + id, "0100", "المنطقة", "شارع " + id, 12_000, "cash", "cash_on_delivery",
            stage, "مرحلة " + stage, null, null, false, false, false, "delivery-" + id, "Ready", driver is null ? null : "drv-1", driver,
            0, false, null, Taken, null, null, null, false);

    private sealed class Answers
    {
        public QueueOrderDto[] Queue = { Q("1", "new"), Q("2", "new"), Q("3", "out", "سعيد") };
        public DriverDto[] Drivers = { new("drv-1", "سعيد", true, "0111", 1, 1, 0) };
        /// <summary>When set, the next queue answer is taken at once but held back until released (a slow reading).</summary>
        public TaskCompletionSource? HoldNextQueue;
        public HttpClient Http() => new(new Handler(async r =>
        {
            var answer = r.RequestUri!.AbsolutePath switch
            {
                "/api/orders/queue" => Json(Queue),
                "/api/delivery/drivers" or "/api/delivery/drivers/all" => Json(Drivers),
                _ => Json(Array.Empty<object>()),
            };
            if (r.RequestUri.AbsolutePath == "/api/orders/queue" && HoldNextQueue is { } hold)
            {
                HoldNextQueue = null;
                await hold.Task;
            }
            return answer;
        })) { BaseAddress = new Uri("http://fixture.invalid") };
    }

    private static readonly UserSummaryDto Manager = new("u1", "مدير", "manager", new[] { "all" });

    private static List<object> Watch(IEnumerable<INotifyCollectionChanged> lists)
    {
        var events = new List<object>();
        foreach (var list in lists) list.CollectionChanged += (_, e) => events.Add(e);
        return events;
    }

    // ---------------- till ----------------

    private static async Task<Cashier.ViewModels.DeliveryViewModel> TillAsync(Answers answers)
    {
        var vm = new Cashier.ViewModels.DeliveryViewModel(new Cashier.Services.AppSession(new Cashier.Services.ApiClient(answers.Http())) { CurrentUser = Manager });
        await vm.LoadAsync();
        return vm;
    }

    private static IEnumerable<INotifyCollectionChanged> Lists(Cashier.ViewModels.DeliveryViewModel vm) =>
        new INotifyCollectionChanged[] { vm.QueueColumns, vm.DriverAccounts, vm.OpenDriverAccounts }
            .Concat(vm.QueueColumns.SelectMany(c => new INotifyCollectionChanged[] { c.Cards, c.ShownCards }));

    [Fact]
    public async Task Till_the_check_never_covers_the_list_with_the_loading_sign()
    {
        var vm = await TillAsync(new Answers());
        var loadingShown = false;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.IsLoading) && vm.IsLoading) loadingShown = true; };

        await vm.AutoRefreshCommand.ExecuteAsync(null);

        Assert.False(loadingShown);
    }

    [Fact]
    public async Task Till_the_same_answer_leaves_every_column_and_card_as_it_is()
    {
        var vm = await TillAsync(new Answers());
        var columns = vm.QueueColumns.ToList();
        var cards = vm.QueueColumns.SelectMany(c => c.ShownCards).ToList();
        var events = Watch(Lists(vm));

        await vm.AutoRefreshCommand.ExecuteAsync(null);

        Assert.Empty(events);
        Assert.Equal(columns, vm.QueueColumns);
        Assert.Equal(cards, vm.QueueColumns.SelectMany(c => c.ShownCards));
    }

    [Fact]
    public async Task Till_an_order_that_moved_replaces_only_its_own_card()
    {
        var answers = new Answers();
        var vm = await TillAsync(answers);
        var newColumn = vm.QueueColumns.Single(c => c.Key == "new");
        var two = newColumn.ShownCards.Single(c => c.OrderId == "2");
        var three = vm.QueueColumns.Single(c => c.Key == "out").ShownCards.Single();
        var headers = new List<string?>();
        newColumn.PropertyChanged += (_, e) => headers.Add(e.PropertyName);

        answers.Queue = new[] { Q("1", "ready"), Q("2", "new"), Q("3", "out", "سعيد") };   // the kitchen finished order 1
        await vm.AutoRefreshCommand.ExecuteAsync(null);

        Assert.Same(newColumn, vm.QueueColumns.Single(c => c.Key == "new"));
        Assert.Same(two, Assert.Single(newColumn.ShownCards));
        Assert.Same(three, vm.QueueColumns.Single(c => c.Key == "out").ShownCards.Single());
        Assert.Equal("1", vm.QueueColumns.Single(c => c.Key == "ready").ShownCards.Single().OrderId);
        Assert.Equal("جديد (1)", newColumn.Header);
        Assert.Contains(nameof(newColumn.Header), headers);
    }

    // Owner, 2026-12-27: «يتغير بس اللي اتغير» - an order that changed keeps its card; what changed changes on it.
    [Fact]
    public async Task Till_an_order_that_changed_keeps_its_own_card_and_changes_only_what_changed()
    {
        var answers = new Answers();
        var vm = await TillAsync(answers);
        var one = vm.QueueColumns.Single(c => c.Key == "new").ShownCards.Single(c => c.OrderId == "1");
        var outColumn = vm.QueueColumns.Single(c => c.Key == "out");
        var three = outColumn.ShownCards.Single();
        var told = new List<string?>();
        three.PropertyChanged += (_, e) => told.Add(e.PropertyName);
        var outEvents = Watch(new INotifyCollectionChanged[] { outColumn.Cards, outColumn.ShownCards });

        answers.Queue = new[] { Q("1", "ready"), Q("2", "new"), Q("3", "out", "كريم") };   // order 1 ready, order 3 given to another driver
        await vm.AutoRefreshCommand.ExecuteAsync(null);

        Assert.Same(one, vm.QueueColumns.Single(c => c.Key == "ready").ShownCards.Single());
        Assert.Equal("ready", one.Order.Stage);
        Assert.Same(three, outColumn.ShownCards.Single());
        Assert.Equal("كريم", three.DriverName);
        Assert.NotEmpty(told);
        Assert.Empty(outEvents);
    }

    [Fact]
    public async Task Till_a_driver_whose_account_changed_keeps_his_row_with_the_new_figures()
    {
        var answers = new Answers();
        var vm = await TillAsync(answers);
        var row = Assert.Single(vm.OpenDriverAccounts);
        var told = new List<string?>();
        row.PropertyChanged += (_, e) => told.Add(e.PropertyName);

        answers.Drivers = new DriverDto[] { new("drv-1", "سعيد", true, "0111", 2, 2, 0) };   // a second order out with him
        await vm.AutoRefreshCommand.ExecuteAsync(null);

        Assert.Same(row, Assert.Single(vm.OpenDriverAccounts));
        Assert.Equal("2 في الطريق", row.OpenText);
        Assert.Contains(nameof(row.OpenText), told);
    }

    [Fact]
    public async Task Till_a_kept_card_still_moves_its_minutes()
    {
        var vm = await TillAsync(new Answers());
        var card = vm.QueueColumns.Single(c => c.Key == "new").ShownCards.First();
        var told = new List<string?>();
        card.PropertyChanged += (_, e) => told.Add(e.PropertyName);

        await vm.AutoRefreshCommand.ExecuteAsync(null);

        Assert.Contains(nameof(card.ElapsedDisplay), told);
        Assert.Contains(nameof(card.IsOverdue), told);
    }

    [Fact]
    public async Task Till_a_driver_whose_account_did_not_change_keeps_his_row()
    {
        var answers = new Answers();
        var vm = await TillAsync(answers);
        var row = Assert.Single(vm.OpenDriverAccounts);

        await vm.AutoRefreshCommand.ExecuteAsync(null);
        Assert.Same(row, Assert.Single(vm.OpenDriverAccounts));

        answers.Drivers = new DriverDto[] { new("drv-1", "سعيد", true, "0111", 0, 0, 0) };   // settled
        await vm.AutoRefreshCommand.ExecuteAsync(null);
        Assert.Empty(vm.OpenDriverAccounts);
        Assert.False(vm.HasOpenDriverAccounts);
    }

    [Fact]
    public async Task Till_opening_the_finished_orders_keeps_the_other_cards()
    {
        var answers = new Answers { Queue = new[] { Q("1", "delivered"), Q("2", "failed") } };
        var vm = await TillAsync(answers);
        var column = vm.QueueColumns.Single(c => c.Key == "delivered");
        var failed = Assert.Single(column.ShownCards);
        Assert.Equal(1, column.DoneCount);

        vm.ToggleDoneCardsCommand.Execute(column);

        Assert.Same(column, vm.QueueColumns.Single(c => c.Key == "delivered"));
        Assert.Same(failed, column.ShownCards[0]);
        Assert.Equal(2, column.ShownCards.Count);
        Assert.True(column.ShowsDone);
        Assert.Equal("اخفي اللي خلصوا", column.DoneToggleLabel);
    }

    /// <summary>Audit 2026-12-27: the list is no longer covered while it is read, so a button can be pressed during a reading;
    /// the reading after the press must not be lost because the earlier one, which carries the old answer, was still going.</summary>
    [Fact]
    public async Task Till_a_press_during_a_reading_still_shows_its_result()
    {
        var answers = new Answers();
        var vm = await TillAsync(answers);
        var hold = new TaskCompletionSource();
        answers.HoldNextQueue = hold;
        var check = vm.AutoRefreshCommand.ExecuteAsync(null);         // the 30-second check takes the old list and is slow

        answers.Queue = new[] { Q("1", "ready"), Q("2", "new"), Q("3", "out", "سعيد") };   // a press moved order 1
        await vm.LoadAsync();                                          // the reading that follows the press
        hold.SetResult();
        await check;

        Assert.Equal("1", Assert.Single(vm.QueueColumns.Single(c => c.Key == "ready").ShownCards).OrderId);
    }

    // ---------------- call center ----------------

    private static async Task<CallCenter.ViewModels.DeliveryViewModel> DeskAsync(Answers answers)
    {
        var vm = new CallCenter.ViewModels.DeliveryViewModel(new CallCenter.Services.AppSession(new CallCenter.Services.ApiClient(answers.Http())) { CurrentUser = Manager });
        await vm.LoadAsync();
        return vm;
    }

    [Fact]
    public async Task Call_center_the_same_answer_leaves_every_card_without_the_loading_sign()
    {
        var vm = await DeskAsync(new Answers());
        var cards = vm.QueueColumns.SelectMany(c => c.ShownCards).ToList();
        var events = Watch(new INotifyCollectionChanged[] { vm.QueueColumns, vm.DriverAccounts, vm.OpenDriverAccounts }
            .Concat(vm.QueueColumns.SelectMany(c => new INotifyCollectionChanged[] { c.Cards, c.ShownCards })));
        var loadingShown = false;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.IsLoading) && vm.IsLoading) loadingShown = true; };

        await vm.AutoRefreshCommand.ExecuteAsync(null);

        Assert.False(loadingShown);
        Assert.Empty(events);
        Assert.Equal(cards, vm.QueueColumns.SelectMany(c => c.ShownCards));
    }

    [Fact]
    public async Task Call_center_an_order_that_moved_replaces_only_its_own_card()
    {
        var answers = new Answers();
        var vm = await DeskAsync(answers);
        var two = vm.QueueColumns.Single(c => c.Key == "new").ShownCards.Single(c => c.OrderId == "2");

        answers.Queue = new[] { Q("1", "ready"), Q("2", "new"), Q("3", "out", "سعيد") };
        await vm.AutoRefreshCommand.ExecuteAsync(null);

        Assert.Same(two, Assert.Single(vm.QueueColumns.Single(c => c.Key == "new").ShownCards));
        Assert.Equal("جديد (1)", vm.QueueColumns.Single(c => c.Key == "new").Header);
    }

    [Fact]
    public async Task Call_center_an_order_that_changed_keeps_its_own_card()
    {
        var answers = new Answers();
        var vm = await DeskAsync(answers);
        var one = vm.QueueColumns.Single(c => c.Key == "new").ShownCards.Single(c => c.OrderId == "1");
        var three = vm.QueueColumns.Single(c => c.Key == "out").ShownCards.Single();

        answers.Queue = new[] { Q("1", "ready"), Q("2", "new"), Q("3", "out", "كريم") };
        await vm.AutoRefreshCommand.ExecuteAsync(null);

        Assert.Same(one, vm.QueueColumns.Single(c => c.Key == "ready").ShownCards.Single());
        Assert.Same(three, vm.QueueColumns.Single(c => c.Key == "out").ShownCards.Single());
        Assert.Equal("كريم", three.DriverName);
    }

    [Fact]
    public async Task Call_center_a_press_during_a_reading_still_shows_its_result()
    {
        var answers = new Answers();
        var vm = await DeskAsync(answers);
        var hold = new TaskCompletionSource();
        answers.HoldNextQueue = hold;
        var check = vm.AutoRefreshCommand.ExecuteAsync(null);

        answers.Queue = new[] { Q("1", "ready"), Q("2", "new"), Q("3", "out", "سعيد") };
        await vm.LoadAsync();
        hold.SetResult();
        await check;

        Assert.Equal("1", Assert.Single(vm.QueueColumns.Single(c => c.Key == "ready").ShownCards).OrderId);
    }
}
