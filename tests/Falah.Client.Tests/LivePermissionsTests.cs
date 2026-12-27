using System.ComponentModel;
using System.Net;
using System.Text;
using Xunit;
using CC = Falah.Client.CallCenterWinUI;
using Till = Falah.Client.CashierWinUI;

namespace Falah.Client.Tests;

/// <summary>Owner, 2026-12-27: «لما بغير الصلاحيات مش بتتحدث هي بتستني الكاشير يسجل خروج و بعدها يسجل دخول». The station asks
/// the server about once a minute (GET /api/auth/me). When nothing changed nothing on screen is touched; when something did,
/// only what depends on it follows - a tab or a screen appears or goes, and a screen whose permission was taken away goes back
/// to the main one. Never in the middle of an operation: the check waits until it is finished.</summary>
public sealed class LivePermissionsTests
{
    private sealed class Server : HttpMessageHandler
    {
        public string[] Permissions { get; set; } = { "pos" };
        public int MeCalls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var path = r.RequestUri!.AbsolutePath;
            string body;
            if (path == "/api/auth/me")
            {
                MeCalls++;
                body = $"{{\"id\":\"actor\",\"name\":\"اختبار\",\"role\":\"cashier\",\"permissions\":[{string.Join(",", Permissions.Select(p => $"\"{p}\""))}]}}";
            }
            else if (r.Method == HttpMethod.Get && path.Contains("shift")) body = "{\"shiftId\":\"shift\",\"shiftName\":\"وردية\"}";
            else body = r.Method == HttpMethod.Get ? "[]" : "{}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static HttpClient Http(Server server) => new(server) { BaseAddress = new Uri("http://fixture.invalid") };

    // ---------------- call center ----------------

    private static (Server Server, CC.Services.AppSession Session, CC.ViewModels.MainViewModel Root) CallCenter(params string[] permissions)
    {
        var server = new Server { Permissions = permissions };
        var session = new CC.Services.AppSession(new CC.Services.ApiClient(Http(server)))
            { CurrentUser = new("actor", "اختبار", "cashier", permissions), ShiftId = "shift" };
        var root = new CC.ViewModels.MainViewModel(session) { CurrentView = session.GetOrderDesk(new()), IsLoggedIn = true };
        return (server, session, root);
    }

    [Fact]
    public async Task Call_center_a_granted_permission_shows_without_signing_in_again()
    {
        var (server, session, root) = CallCenter("pos");
        var changed = new List<string?>();
        root.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        server.Permissions = new[] { "pos", "delivery_manage" };

        await root.RefreshPermissionsAsync();

        Assert.True(session.HasPermission("delivery_manage"));
        Assert.True(root.CanSeeDelivery);
        Assert.Contains(nameof(root.CanSeeDelivery), changed);
        Assert.True(root.IsLoggedIn);
        root.Stop();
    }

    [Fact]
    public async Task Call_center_the_same_permissions_touch_nothing_on_screen()
    {
        var (server, session, root) = CallCenter("pos", "delivery_manage");
        var desk = session.GetOrderDesk(new());
        var changed = new List<string?>();
        root.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        ((INotifyPropertyChanged)desk).PropertyChanged += (_, e) => changed.Add("desk." + e.PropertyName);
        server.Permissions = new[] { "delivery_manage", "pos" };   // same set, another order

        await root.RefreshPermissionsAsync();

        Assert.Equal(1, server.MeCalls);
        Assert.Empty(changed);
        Assert.Same(desk, root.CurrentView);
        root.Stop();
    }

    [Fact]
    public async Task Call_center_a_screen_whose_permission_was_taken_goes_back_to_the_order_desk()
    {
        var (server, session, root) = CallCenter("pos", "delivery_manage");
        root.NavigateCommand.Execute("delivery");
        Assert.Equal("delivery", root.Section);
        server.Permissions = new[] { "pos" };

        await root.RefreshPermissionsAsync();

        Assert.False(root.CanSeeDelivery);
        Assert.Equal("desk", root.Section);
        Assert.Same(session.GetOrderDesk(new()), root.CurrentView);
        root.Stop();
    }

    [Fact]
    public async Task Call_center_losing_pos_returns_to_the_pin_screen_with_the_reason()
    {
        var (server, _, root) = CallCenter("pos");
        server.Permissions = new[] { "reports_view" };

        await root.RefreshPermissionsAsync();

        Assert.False(root.IsLoggedIn);
        var login = Assert.IsType<CC.ViewModels.LoginViewModel>(root.CurrentView);
        Assert.False(string.IsNullOrEmpty(login.ErrorMessage));
        root.Stop();
    }

    [Fact]
    public async Task Call_center_the_check_waits_while_an_order_is_being_sent()
    {
        var (server, session, root) = CallCenter("pos");
        session.GetOrderDesk(new()).IsProcessingCheckout = true;
        server.Permissions = new[] { "pos", "delivery_manage" };

        await root.RefreshPermissionsAsync();

        Assert.Equal(0, server.MeCalls);
        Assert.False(session.HasPermission("delivery_manage"));
        root.Stop();
    }

    // ---------------- till ----------------

    private static (Server Server, Till.Services.AppSession Session, Till.ViewModels.MainViewModel Root) Cashier(params string[] permissions)
    {
        var server = new Server { Permissions = permissions };
        var session = new Till.Services.AppSession(new Till.Services.ApiClient(Http(server)))
            { CurrentUser = new("actor", "اختبار", "cashier", permissions), ShiftId = "shift" };
        var root = new Till.ViewModels.MainViewModel(session);
        return (server, session, root);
    }

    [Fact]
    public async Task Till_a_cashier_given_a_management_permission_gets_the_bar_and_stays_on_the_same_order()
    {
        var (server, session, root) = Cashier("pos");
        var till = session.GetCashier(root.Header);
        root.CurrentView = till; root.IsLoggedIn = true;
        till.Cart.Add(new Till.Models.CartLine { ProductId = "p", ProductName = "ساندوتش فول", UnitPricePiastres = 1000 });
        server.Permissions = new[] { "pos", "reports_view" };

        await root.RefreshPermissionsAsync();

        var shell = Assert.IsType<Till.ViewModels.ShellViewModel>(root.CurrentView);
        Assert.Equal("cashier", shell.SelectedItem?.Key);
        Assert.Same(till, shell.CurrentPage);
        Assert.Single(till.Cart);
        Assert.Contains(shell.NavItems, i => i.Key == "reports");
        root.Stop();
    }

    [Fact]
    public async Task Till_a_screen_whose_permission_was_taken_leaves_the_bar_and_the_screen_goes_back_to_the_first()
    {
        var (server, session, root) = Cashier("pos", "reports_view", "users_manage");
        var shell = new Till.ViewModels.ShellViewModel(session, root.Header);
        root.CurrentView = shell; root.IsLoggedIn = true;
        shell.NavigateCommand.Execute(shell.NavItems.Single(i => i.Key == "users"));
        Assert.Equal("users", shell.SelectedItem?.Key);
        server.Permissions = new[] { "pos", "reports_view" };

        await root.RefreshPermissionsAsync();

        Assert.Same(shell, root.CurrentView);
        Assert.DoesNotContain(shell.NavItems, i => i.Key == "users");
        Assert.NotEqual("users", shell.SelectedItem?.Key);
        Assert.Same(shell.NavItems[0], shell.SelectedItem);
        root.Stop();
    }

    [Fact]
    public async Task Till_the_same_permissions_touch_nothing_on_screen()
    {
        var (server, session, root) = Cashier("pos", "reports_view");
        var shell = new Till.ViewModels.ShellViewModel(session, root.Header);
        root.CurrentView = shell; root.IsLoggedIn = true;
        var page = shell.CurrentPage;
        var changed = new List<string?>();
        root.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        shell.PropertyChanged += (_, e) => changed.Add("shell." + e.PropertyName);

        await root.RefreshPermissionsAsync();

        Assert.Equal(1, server.MeCalls);
        Assert.Empty(changed);
        Assert.Same(page, shell.CurrentPage);
        root.Stop();
    }
}
