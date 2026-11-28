using System.Net;
using System.Text;
using System.Text.Json;
using Falah.Application.Orders;
using Falah.Client.CashierWinUI.Services;
using Falah.Client.CashierWinUI.ViewModels;
using Xunit;

namespace Falah.Client.Tests;

/// <summary>Owner, restaurant trial 2026-11-27: «تعديل» on the till's queue opens the order's lines; the edit is sent
/// as the whole new list, once per press; without «delivery_edit» a manager's PIN is asked for first.</summary>
[Collection(RetainedRequestStorageCollection.Name)]
public sealed class DeliveryEditClientTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "falah-edit-" + Guid.NewGuid().ToString("N"));
    private readonly IRetainedRequestStore? _previous = RetainedRequestStorage.Current;

    public DeliveryEditClientTests() => RetainedRequestStorage.Current = new FileRetainedRequestStore(_dir);

    public void Dispose()
    {
        RetainedRequestStorage.Current = _previous;
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request);
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static QueueOrderDto Card(bool canEdit = true, bool amended = false) =>
        new("o1", "د12", "delivery", "أحمد", "0101", "المنطقة", "شارع النصر", 12_000, "cash", "cash_on_delivery",
            "preparing", "قيد التحضير", "mark_ready", "جاهز للتسليم", true, true, true, "delivery-o1", "Preparing", null, null, 12_000, false, null,
            DateTimeOffset.UtcNow, null, null, null, false, CanEdit: canEdit, IsAmended: amended);

    private const string OrderJson = """
        {"id":"o1","orderNumber":"د12","sequenceNumber":7,"orderType":"delivery","paymentMethod":"cash",
         "items":[{"productName":"كفتة","variantName":"صمون","unitPricePiastres":10000,"quantity":1,"totalPricePiastres":10000,"priceRuleName":null,"notes":null,"productId":"kofta","variantId":"k-s"},
                  {"productName":"بيبسي","variantName":null,"unitPricePiastres":2000,"quantity":1,"totalPricePiastres":2000,"priceRuleName":null,"notes":null,"productId":"pepsi","variantId":null}],
         "subtotalPiastres":12000,"taxAmountPiastres":0,"compAmountPiastres":0,"totalPiastres":12000,"amountPaidPiastres":0,"changeDuePiastres":0,
         "status":"preparing","isPaid":false,"electronicPaymentStatus":null,"refundAmountPiastres":0,"createdAtUtc":"2026-11-27T10:00:00Z","cashierId":"u1",
         "customerName":"أحمد","customerPhone":"0101","deliveryFeePiastres":0,"discountPiastres":0,"shiftId":"shift"}
        """;

    private const string MenuJson = """
        {"categories":[{"id":"c1","name":"سندوتشات","icon":null,"products":[
          {"id":"kofta","name":"كفتة","basePricePiastres":10000,"sendToGrill":true,"isAvailable":true,"variants":[{"id":"k-s","name":"صمون","pricePiastres":10000}],"applicableOffers":[],"preparationStation":"Charcoal"},
          {"id":"shish","name":"وجبة شيش","basePricePiastres":19000,"sendToGrill":true,"isAvailable":true,"variants":[],"applicableOffers":[],"preparationStation":"Charcoal"},
          {"id":"pepsi","name":"بيبسي","basePricePiastres":2000,"sendToGrill":false,"isAvailable":true,"variants":[],"applicableOffers":[],"preparationStation":null}]}],
         "bestSellerProductIds":[]}
        """;

    private static (DeliveryViewModel Vm, List<(string Path, JsonElement Body)> Sent) Screen(QueueOrderDto card, params string[] permissions) =>
        Screen(card, null, permissions);

    /// <summary><paramref name="amend"/> answers the n-th amend call (1-based); null answers success.</summary>
    private static (DeliveryViewModel Vm, List<(string Path, JsonElement Body)> Sent) Screen(QueueOrderDto card,
        Func<int, HttpResponseMessage?>? amend, params string[] permissions)
    {
        var sent = new List<(string, JsonElement)>();
        var amendCalls = 0;
        var http = new HttpClient(new Handler(async r =>
        {
            var path = r.RequestUri!.AbsolutePath;
            if (r.Method == HttpMethod.Get)
                return path switch
                {
                    "/api/orders/queue" => Json(JsonSerializer.Serialize(new[] { card }, Web)),
                    "/api/orders/o1" => Json(OrderJson),
                    "/api/menu" => Json(MenuJson),
                    _ => Json("[]"),
                };
            sent.Add((path, JsonDocument.Parse(await r.Content!.ReadAsStringAsync()).RootElement.Clone()));
            if (path == "/api/orders/amend-delivery" && amend?.Invoke(++amendCalls) is { } answer) return answer;
            return path switch
            {
                "/api/approvals/issue" => Json("""{"approvalId":"apr-1","approverUserId":"mgr","approverName":"المدير","action":"delivery_edit","approvedAtUtc":"2026-11-27T10:00:00Z"}"""),
                "/api/orders/amend-delivery" => Json("""{"orderId":"o1","orderNumber":"د12","totalPiastres":29000,"wasReplayed":false,"printJobsQueued":true}"""),
                _ => Json("{}"),
            };
        })) { BaseAddress = new Uri("http://fixture.invalid") };
        var session = new AppSession(new ApiClient(http))
        { CurrentUser = new("u1", "المستخدم", "cashier", permissions), ShiftId = "shift" };
        return (new DeliveryViewModel(session), sent);
    }

    [Fact]
    public async Task An_edit_sends_the_whole_new_list_and_the_queue_says_it_was_edited()
    {
        var (vm, sent) = Screen(Card(), "pos", "delivery_manage", "delivery_edit");
        await vm.LoadAsync();
        var card = vm.DeliveryStages.SelectMany(s => s.Cards).Single();
        Assert.True(card.CanEdit);

        await vm.OpenEditCommand.ExecuteAsync(card);
        Assert.True(vm.IsEditOpen);
        Assert.False(vm.EditAsksForPin);
        vm.EditRemoveCommand.Execute(vm.EditDraft!.Lines.Single(l => l.ProductId == "pepsi"));
        vm.EditDraft.Search = "شيش";
        vm.EditAddCommand.Execute(vm.EditDraft.Results.Single());
        await vm.SaveEditCommand.ExecuteAsync(null);

        var amend = sent.Single(s => s.Path == "/api/orders/amend-delivery").Body;
        Assert.Equal("o1", amend.GetProperty("orderId").GetString());
        Assert.Equal("Receipt", amend.GetProperty("customerPrintRoute").GetString());
        var items = amend.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("productId").GetString()).OrderBy(x => x).ToList();
        Assert.Equal(new[] { "kofta", "shish" }, items);
        Assert.False(vm.IsEditOpen);
        Assert.Contains("اتعدّل الأوردر د12", vm.ActionNote);
        Assert.DoesNotContain(sent, s => s.Path == "/api/approvals/issue");
    }

    [Fact]
    public async Task Without_the_permission_the_managers_pin_is_asked_for_and_spent_on_the_edit()
    {
        var (vm, sent) = Screen(Card(), "pos", "delivery_manage");
        await vm.LoadAsync();
        await vm.OpenEditCommand.ExecuteAsync(vm.DeliveryStages.SelectMany(s => s.Cards).Single());
        Assert.True(vm.EditAsksForPin);
        vm.EditIncreaseCommand.Execute(vm.EditDraft!.Lines.First());

        await vm.SaveEditCommand.ExecuteAsync(null);
        Assert.Equal("تعديل الأوردر محتاج رمز المدير.", vm.EditError);
        Assert.Empty(sent);

        vm.EditManagerPin = "4321";
        await vm.SaveEditCommand.ExecuteAsync(null);
        Assert.Equal("delivery_edit", sent[0].Body.GetProperty("action").GetString());
        Assert.Equal("apr-1", sent.Single(s => s.Path == "/api/orders/amend-delivery").Body.GetProperty("managerApprovalId").GetString());
    }

    [Fact]
    public async Task Nothing_is_sent_for_an_unchanged_order()
    {
        var (vm, sent) = Screen(Card(), "pos", "delivery_manage", "delivery_edit");
        await vm.LoadAsync();
        await vm.OpenEditCommand.ExecuteAsync(vm.DeliveryStages.SelectMany(s => s.Cards).Single());

        await vm.SaveEditCommand.ExecuteAsync(null);
        Assert.Equal("ما غيّرتش حاجة في الأوردر.", vm.EditError);
        Assert.Empty(sent);
    }

    [Fact]
    public async Task An_order_that_cannot_be_edited_offers_no_edit()
    {
        var (vm, sent) = Screen(Card(canEdit: false, amended: true), "pos", "delivery_manage", "delivery_edit");
        await vm.LoadAsync();
        var card = vm.DeliveryStages.SelectMany(s => s.Cards).Single();
        Assert.False(card.CanEdit);
        Assert.True(card.IsAmended);

        await vm.OpenEditCommand.ExecuteAsync(card);
        Assert.False(vm.IsEditOpen);
    }

    /// <summary>Review 2026-11-28: after a lost answer the operator could change the draft and save again under the
    /// same request id - the server answered with the first edit and the screen said the second was saved.</summary>
    [Fact]
    public async Task After_a_lost_answer_the_draft_is_locked_and_the_same_edit_is_sent_again()
    {
        var (vm, sent) = Screen(Card(), n => n == 1 ? throw new HttpRequestException("timeout") : (HttpResponseMessage?)null, "pos", "delivery_manage", "delivery_edit");
        await vm.LoadAsync();
        await vm.OpenEditCommand.ExecuteAsync(vm.DeliveryStages.SelectMany(s => s.Cards).Single());
        vm.EditRemoveCommand.Execute(vm.EditDraft!.Lines.Single(l => l.ProductId == "pepsi"));

        await vm.SaveEditCommand.ExecuteAsync(null);
        Assert.True(vm.IsEditOpen);
        Assert.True(vm.IsEditUnresolved);
        Assert.False(vm.CanChangeEdit);
        vm.EditRemoveCommand.Execute(vm.EditDraft!.Lines.Single(l => l.ProductId == "kofta"));   // refused while unresolved
        Assert.Single(vm.EditDraft.Lines);

        await vm.SaveEditCommand.ExecuteAsync(null);
        var amends = sent.Where(s => s.Path == "/api/orders/amend-delivery").Select(s => s.Body).ToList();
        Assert.Equal(2, amends.Count);
        Assert.Equal(amends[0].GetProperty("requestId").GetString(), amends[1].GetProperty("requestId").GetString());
        Assert.Equal(amends[0].GetProperty("items").GetRawText(), amends[1].GetProperty("items").GetRawText());
        Assert.False(vm.IsEditOpen);
        Assert.Contains("اتعدّل الأوردر", vm.ActionNote);
    }

    [Fact]
    public async Task A_refused_edit_frees_the_draft_and_the_next_save_is_a_new_request()
    {
        var refused = new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
        { Content = new StringContent("""{"error":"العرض «عرض» فاضل منه 0 قطعة النهارده بس."}""", Encoding.UTF8, "application/json") };
        var (vm, sent) = Screen(Card(), n => n == 1 ? refused : (HttpResponseMessage?)null, "pos", "delivery_manage", "delivery_edit");
        await vm.LoadAsync();
        await vm.OpenEditCommand.ExecuteAsync(vm.DeliveryStages.SelectMany(s => s.Cards).Single());
        vm.EditIncreaseCommand.Execute(vm.EditDraft!.Lines.First());

        await vm.SaveEditCommand.ExecuteAsync(null);
        Assert.False(vm.IsEditUnresolved);
        Assert.True(vm.CanChangeEdit);
        vm.EditRemoveCommand.Execute(vm.EditDraft!.Lines.Single(l => l.ProductId == "pepsi"));
        await vm.SaveEditCommand.ExecuteAsync(null);

        var ids = sent.Where(s => s.Path == "/api/orders/amend-delivery").Select(s => s.Body.GetProperty("requestId").GetString()).ToList();
        Assert.Equal(2, ids.Count);
        Assert.NotEqual(ids[0], ids[1]);
        Assert.False(vm.IsEditOpen);
    }
}
