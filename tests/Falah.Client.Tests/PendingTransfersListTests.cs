using System.Net;
using System.Text;
using Falah.Application.Users;
using Falah.Client.CashierWinUI.Services;
using Falah.Client.CashierWinUI.ViewModels;
using Xunit;

namespace Falah.Client.Tests;

/// <summary>Owner decision 2026-11-25 (audit U19): the till lists the InstaPay/wallet transfers still waiting, and picking
/// one opens it in the order lookup, where its "مراجعة التحويل المعلق" action already is.</summary>
[Collection(RetainedRequestStorageCollection.Name)]
public sealed class PendingTransfersListTests
{
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request);
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task The_waiting_transfers_are_listed_and_one_opens_in_the_lookup()
    {
        var lookedUp = new List<string>();
        var session = new AppSession(new ApiClient(new HttpClient(new Handler(r =>
        {
            var path = r.RequestUri!.PathAndQuery;
            if (path == "/api/orders/pending-transfers")
                return Task.FromResult(Json("""[{"orderId":"o1","orderNumber":"#0130","method":"instapay","amountPiastres":4500,"customerName":null,"createdAtUtc":"2026-11-25T01:02:00+00:00"}]"""));
            lookedUp.Add(path);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        })) { BaseAddress = new Uri("http://test") }))
        { CurrentUser = new UserSummaryDto("cashier", "كاشير", "cashier", new[] { "pos" }), ShiftId = "shift" };
        var vm = session.GetCashier(new());

        await vm.LoadPendingTransfersCommand.ExecuteAsync(null);

        Assert.True(vm.HasPendingTransfers);
        var row = Assert.Single(vm.PendingTransfers);
        Assert.Equal(4500, row.AmountPiastres);

        await vm.OpenPendingTransferCommand.ExecuteAsync(row);
        Assert.Equal("#0130", vm.OrderLookupNumber);
        // Owner, 2026-12-02: by the order's id - looking it up again by its printed number opens the newest order with that number.
        Assert.Equal("/api/orders/o1", Assert.Single(lookedUp));
    }

    private static AppSession Session(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) =>
        new(new ApiClient(new HttpClient(new Handler(send)) { BaseAddress = new Uri("http://test") }))
        { CurrentUser = new UserSummaryDto("cashier", "كاشير", "cashier", new[] { "pos" }), ShiftId = "shift" };

    private const string Match1 = """{"orderId":"old","orderNumber":"#177","orderType":"takeaway","status":"completed","totalPiastres":4500,"customerName":null,"createdAtUtc":"2026-12-01T20:00:00+00:00","isPaid":false,"awaitingCollection":false,"electronicPaymentStatus":"pending"}""";
    private const string Match2 = """{"orderId":"new","orderNumber":"#177","orderType":"takeaway","status":"completed","totalPiastres":9000,"customerName":null,"createdAtUtc":"2026-12-02T10:00:00+00:00","isPaid":true,"awaitingCollection":false,"electronicPaymentStatus":null}""";

    [Fact]
    public async Task A_number_two_orders_share_offers_a_choice_and_the_chosen_one_opens_by_its_id()
    {
        var requested = new List<string>();
        var vm = Session(r =>
        {
            var path = r.RequestUri!.PathAndQuery;
            requested.Add(path);
            if (path.StartsWith("/api/orders/lookup-matches")) return Task.FromResult(Json($"[{Match2},{Match1}]"));
            if (path == "/api/orders/old") return Task.FromResult(Json("""{"id":"old","orderNumber":"#177","items":[]}"""));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }).GetCashier(new());
        vm.OrderLookupNumber = "177";

        await vm.SearchOrderCommand.ExecuteAsync(null);

        Assert.Null(vm.OrderLookupResult);                      // nothing is opened until one is chosen
        Assert.Equal(new[] { "new", "old" }, vm.OrderLookupMatches.Select(m => m.OrderId));
        Assert.True(vm.HasOrderMatches);
        Assert.Contains("2 طلب", vm.OrderLookupError);
        Assert.DoesNotContain(requested, p => p.StartsWith("/api/orders/lookup?"));

        await vm.OpenOrderMatchCommand.ExecuteAsync(vm.OrderLookupMatches[1]);   // yesterday's transfer, not the newest

        Assert.Equal("old", vm.OrderLookupResult!.Id);
        Assert.False(vm.HasOrderMatches);
        Assert.Null(vm.OrderLookupError);
    }

    [Fact]
    public async Task A_number_only_one_order_has_opens_straight_away()
    {
        var vm = Session(r =>
        {
            var path = r.RequestUri!.PathAndQuery;
            if (path.StartsWith("/api/orders/lookup-matches")) return Task.FromResult(Json($"[{Match2}]"));
            if (path.StartsWith("/api/orders/lookup?")) return Task.FromResult(Json("""{"id":"new","orderNumber":"#177","items":[]}"""));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }).GetCashier(new());
        vm.OrderLookupNumber = "177";

        await vm.SearchOrderCommand.ExecuteAsync(null);

        Assert.Equal("new", vm.OrderLookupResult!.Id);
        Assert.False(vm.HasOrderMatches);
    }

    [Fact]
    public async Task No_waiting_transfer_says_so()
    {
        var session = new AppSession(new ApiClient(new HttpClient(new Handler(_ => Task.FromResult(Json("[]")))) { BaseAddress = new Uri("http://test") }))
        { CurrentUser = new UserSummaryDto("cashier", "كاشير", "cashier", new[] { "pos" }), ShiftId = "shift" };
        var vm = session.GetCashier(new());

        await vm.LoadPendingTransfersCommand.ExecuteAsync(null);

        Assert.False(vm.HasPendingTransfers);
        Assert.Equal("ما فيش تحويلات مستنية تأكيد.", vm.ReprintStatusMessage);
    }
}
