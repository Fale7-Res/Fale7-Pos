using System.Net;
using System.Text;
using Xunit;
using CC = Falah.Client.CallCenterWinUI;
using Till = Falah.Client.CashierWinUI;

namespace Falah.Client.Tests;

/// <summary>Owner, 2026-12-27: an order typed and never registered came back to the basket at the next sign-in («لقيت فالسله
/// اوردر تاني نفس الاوردر التجريبي»), because every user's baskets are kept for the life of the app and «قفل» left them. Now
/// «قفل» asks first when a basket holds an order that was not registered (choice ج): «امسح واقفل» empties every basket, «رجوع»
/// keeps it on screen. With nothing typed it locks at once, and the last «اتسجل الطلب» card does not wait for the next user.</summary>
public sealed class LockAsksAboutUnregisteredOrderTests
{
    private const string CheckoutOk = "{\"orderId\":\"order\",\"orderNumber\":\"د5\",\"totalPiastres\":11000,\"printJobsQueued\":true}";

    private static HttpClient Http(Func<HttpRequestMessage, string> answer) =>
        new(new Fixed(answer)) { BaseAddress = new Uri("http://fixture.invalid") };

    private sealed class Fixed(Func<HttpRequestMessage, string> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer(request), Encoding.UTF8, "application/json") });
    }

    private static string Answer(HttpRequestMessage r) =>
        r.RequestUri!.AbsolutePath.Contains("checkout") ? CheckoutOk
        : r.Method == HttpMethod.Get && r.RequestUri.AbsolutePath.Contains("shift") ? "{\"shiftId\":\"shift\",\"shiftName\":\"وردية\"}"
        : r.Method == HttpMethod.Get ? "[]" : "{}";

    // ---------------- call center ----------------

    private static (CC.Services.AppSession Session, CC.ViewModels.CallCenterViewModel Desk, CC.ViewModels.MainViewModel Root) CallCenter()
    {
        var session = new CC.Services.AppSession(new CC.Services.ApiClient(Http(Answer)))
            { CurrentUser = new("actor", "اختبار", "cashier", new[] { "pos" }), ShiftId = "shift" };
        var desk = session.GetOrderDesk(new());
        var root = new CC.ViewModels.MainViewModel(session) { CurrentView = desk, IsLoggedIn = true };
        return (session, desk, root);
    }

    private static void TypeOrder(CC.ViewModels.CallCenterViewModel desk, string name)
    {
        desk.CustomerPhone = "01000000000"; desk.CustomerName = name;
        desk.DeliveryArea = "منطقة"; desk.DeliveryStreet = "شارع";
        desk.SelectedDeliveryService = System.Text.Json.JsonSerializer.Deserialize<Falah.Application.Delivery.DeliveryServiceDto>(
            """{"id":"service","name":"خدمة","feePiastres":1000,"active":true}""",
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        desk.Cart.Add(new CC.Models.CartLine { ProductId = "p", ProductName = "صنف", UnitPricePiastres = 10000 });
    }

    [Fact]
    public void Call_center_lock_with_an_unregistered_order_asks_first_and_names_it()
    {
        var (_, desk, root) = CallCenter();
        TypeOrder(desk, "محمد");

        root.LockCommand.Execute(null);

        Assert.True(root.IsLockQuestionOpen);
        Assert.Contains("محمد", root.LockQuestion);
        Assert.True(root.IsLoggedIn);
        Assert.Same(desk, root.CurrentView);
        root.Stop();
    }

    [Fact]
    public void Call_center_back_keeps_the_order_on_screen()
    {
        var (_, desk, root) = CallCenter();
        TypeOrder(desk, "محمد");
        root.LockCommand.Execute(null);

        root.CancelLockCommand.Execute(null);

        Assert.False(root.IsLockQuestionOpen);
        Assert.True(root.IsLoggedIn);
        Assert.Single(desk.Cart);
        Assert.Equal("محمد", desk.CustomerName);
        root.Stop();
    }

    [Fact]
    public void Call_center_discard_and_lock_empties_every_basket_so_nothing_comes_back_at_the_next_sign_in()
    {
        var (session, desk, root) = CallCenter();
        TypeOrder(desk, "محمد");
        desk.AddBasketCommand.Execute(null);
        desk.CustomerPhone = "01111111111";
        root.LockCommand.Execute(null);
        Assert.Contains("01111111111", root.LockQuestion);

        root.DiscardAndLockCommand.Execute(null);

        Assert.False(root.IsLockQuestionOpen);
        Assert.False(root.IsLoggedIn);
        Assert.IsType<CC.ViewModels.LoginViewModel>(root.CurrentView);
        var again = session.GetOrderDesk(new());
        Assert.Single(again.Baskets);
        Assert.Empty(again.Cart);
        Assert.Equal(("", ""), (again.CustomerName, again.CustomerPhone));
        Assert.Empty(again.UnregisteredOrders());
        root.Stop();
    }

    [Fact]
    public void Call_center_discard_and_lock_while_a_saved_address_is_being_edited_keeps_the_order_and_says_why()
    {
        var (_, desk, root) = CallCenter();
        TypeOrder(desk, "محمد");
        desk.EditingAddressId = "address";
        root.LockCommand.Execute(null);

        root.DiscardAndLockCommand.Execute(null);

        Assert.True(root.IsLoggedIn);
        Assert.True(root.IsLockQuestionOpen);
        Assert.DoesNotContain("تمسحه وتقفل", root.LockQuestion);
        Assert.Single(desk.Cart);
        root.Stop();
    }

    [Fact]
    public async Task Call_center_lock_after_a_registered_order_locks_at_once_and_forgets_its_card()
    {
        var (_, desk, root) = CallCenter();
        TypeOrder(desk, "محمد");
        await desk.SubmitOrderCommand.ExecuteAsync(null);
        Assert.True(desk.HasCheckoutResult);

        root.LockCommand.Execute(null);

        Assert.False(root.IsLockQuestionOpen);
        Assert.False(root.IsLoggedIn);
        Assert.False(desk.HasCheckoutResult);
        root.Stop();
    }

    // ---------------- till ----------------

    private static (Till.Services.AppSession Session, Till.ViewModels.CashierViewModel Till, Till.ViewModels.MainViewModel Root) Cashier()
    {
        var session = new Till.Services.AppSession(new Till.Services.ApiClient(Http(Answer)))
            { CurrentUser = new("actor", "اختبار", "cashier", new[] { "pos" }), ShiftId = "shift" };
        var root = new Till.ViewModels.MainViewModel(session);
        var till = session.GetCashier(root.Header);
        root.CurrentView = till; root.IsLoggedIn = true;
        return (session, till, root);
    }

    [Fact]
    public void Till_lock_with_an_unregistered_order_asks_first_and_back_keeps_it()
    {
        var (_, till, root) = Cashier();
        till.Cart.Add(new Till.Models.CartLine { ProductId = "p", ProductName = "ساندوتش فول", UnitPricePiastres = 1000 });

        root.LockCommand.Execute(null);
        Assert.True(root.IsLockQuestionOpen);
        Assert.Contains("سلة 1", root.LockQuestion);
        Assert.True(root.IsLoggedIn);

        root.CancelLockCommand.Execute(null);
        Assert.False(root.IsLockQuestionOpen);
        Assert.Single(till.Cart);
        root.Stop();
    }

    [Fact]
    public void Till_discard_and_lock_empties_every_basket()
    {
        var (session, till, root) = Cashier();
        till.Cart.Add(new Till.Models.CartLine { ProductId = "p", ProductName = "ساندوتش فول", UnitPricePiastres = 1000 });
        till.AddBasketCommand.Execute(null);
        till.Cart.Add(new Till.Models.CartLine { ProductId = "q", ProductName = "كانز", UnitPricePiastres = 1500 });
        root.LockCommand.Execute(null);

        root.DiscardAndLockCommand.Execute(null);

        Assert.False(root.IsLoggedIn);
        var again = session.GetCashier(root.Header);
        Assert.Single(again.Baskets);
        Assert.Empty(again.Cart);
        Assert.Empty(again.UnregisteredOrders());
        root.Stop();
    }

    [Fact]
    public void Till_discard_and_lock_with_the_payment_window_open_keeps_the_order_and_says_why()
    {
        var (_, till, root) = Cashier();
        till.Cart.Add(new Till.Models.CartLine { ProductId = "p", ProductName = "ساندوتش فول", UnitPricePiastres = 1000 });
        till.IsCheckoutOpen = true;
        root.LockCommand.Execute(null);

        root.DiscardAndLockCommand.Execute(null);

        Assert.True(root.IsLoggedIn);
        Assert.True(root.IsLockQuestionOpen);
        Assert.Contains("اقفل", root.LockQuestion);
        Assert.DoesNotContain("تمسحه وتقفل", root.LockQuestion);
        Assert.Single(till.Cart);
        root.Stop();
    }

    [Fact]
    public void Till_lock_with_nothing_typed_locks_at_once()
    {
        var (_, _, root) = Cashier();

        root.LockCommand.Execute(null);

        Assert.False(root.IsLockQuestionOpen);
        Assert.False(root.IsLoggedIn);
        root.Stop();
    }
}
