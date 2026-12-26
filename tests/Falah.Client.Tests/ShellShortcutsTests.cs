using System.Net;
using System.Net.Http.Json;
using Falah.Application.Inventory;
using Falah.Client.CashierWinUI.Services;
using Falah.Client.CashierWinUI.ViewModels;
using Xunit;

namespace Falah.Client.Tests;

/// <summary>Owner, 2026-12-26 («لو فى حاجه فى الفيديو وناقصه عندنا اعملها»): the storeroom's shortages counted on the bar, and the
/// dashboard's four shortcuts with the same counts.</summary>
public sealed class ShellShortcutsTests
{
    private sealed class Handler(List<string> paths) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (paths) paths.Add(path);
            return Task.FromResult(path == "/api/inventory/items"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { Item("a", true, true), Item("b", true, false), Item("c", false, true) }) }
                : new HttpResponseMessage(HttpStatusCode.Forbidden));
        }

        private static InventoryItemDto Item(string id, bool active, bool low) =>
            new(id, id, "خامات", "kg", 1000, active, false, "none", null, low ? 0 : 5000, low);
    }

    private static (ShellViewModel Shell, List<string> Paths) Shell(params string[] permissions)
    {
        var paths = new List<string>();
        var session = new AppSession(new ApiClient(new HttpClient(new Handler(paths)) { BaseAddress = new Uri("http://fixture.invalid") }))
        { CurrentUser = new("u1", "مستخدم", "manager", permissions) };
        return (new ShellViewModel(session, new HeaderViewModel()), paths);
    }

    [Fact]
    public async Task Only_active_items_under_their_minimum_are_counted_and_the_dashboard_shows_the_same_number()
    {
        var (shell, _) = Shell("all");

        await shell.RefreshStockBadgeAsync();

        Assert.Equal("1", shell.StockBadgeText);
        var stock = Assert.IsType<OwnerDashboardViewModel>(shell.CurrentPage).Shortcuts.Single(s => s.Key == "inventory");
        Assert.Equal("1", stock.Badge);
        Assert.True(stock.HasBadge && stock.IsUrgent);
        Assert.Equal("المخزون، 1 صنف ناقص", stock.AccessibleName);
    }

    [Fact]
    public async Task A_user_without_the_stock_screen_never_asks_for_stock_and_has_no_shortcut_to_it()
    {
        var (shell, paths) = Shell("reports_view");

        await shell.RefreshStockBadgeAsync();

        Assert.DoesNotContain("/api/inventory/items", paths);
        Assert.Equal(["daily_statement"], Assert.IsType<OwnerDashboardViewModel>(shell.CurrentPage).Shortcuts.Select(s => s.Key));
    }

    [Fact]
    public void A_shortcut_opens_its_screen()
    {
        var (shell, _) = Shell("all");
        var dashboard = Assert.IsType<OwnerDashboardViewModel>(shell.CurrentPage);

        dashboard.OpenShortcutCommand.Execute(dashboard.Shortcuts.Single(s => s.Key == "inventory"));

        Assert.Equal("inventory", shell.SelectedItem?.Key);
    }

    [Fact]
    public void An_empty_queue_carries_no_number()
    {
        var (shell, _) = Shell("all");
        var dashboard = Assert.IsType<OwnerDashboardViewModel>(shell.CurrentPage);

        dashboard.ShowBadges("0", false, "");

        Assert.All(dashboard.Shortcuts, s => Assert.False(s.HasBadge));
        Assert.Equal("لا طلبات منتظرة", dashboard.Shortcuts.Single(s => s.Key == "delivery").Caption);
    }
}
