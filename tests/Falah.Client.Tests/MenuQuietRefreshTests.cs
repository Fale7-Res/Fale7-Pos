using System.Collections.Specialized;
using System.Net;
using System.Text;
using System.Text.Json;
using Falah.Application.Menu;
using Falah.Application.Users;
using Xunit;
using Cashier = Falah.Client.CashierWinUI;
using CallCenter = Falah.Client.CallCenterWinUI;

namespace Falah.Client.Tests;

/// <summary>Owner, 2026-12-26: «حل مشكلة الريلود المفاجئ اللي بيحصل كل شوية» - «منأثرش على الفحص ... ونلغي ريلود الـ UI». The
/// menu is still asked every minute; when the answer is the same nothing on screen changes, and when one item changed only
/// that item's card is replaced. Both stations.</summary>
public sealed class MenuQuietRefreshTests
{
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(send(request));
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static HttpResponseMessage Json(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value, Web), Encoding.UTF8, "application/json") };

    private static MenuProductDto Product(string id, string name, long price) =>
        new(id, name, price, false, true, Array.Empty<MenuVariantDto>(), Array.Empty<MenuOfferDto>(), null);

    private static MenuResponse Menu(long koftaPrice = 9_000) => new(
        new[]
        {
            new MenuCategoryDto("c1", "ساندوتشات", null, new[] { Product("kofta", "كفتة", koftaPrice), Product("liver", "كبدة", 5_000) }),
            new MenuCategoryDto("c2", "وجبات", null, new[] { Product("meal", "وجبة", 10_000) }),
        },
        new[] { "liver" }, null);

    private static HttpClient Server(Func<MenuResponse> menu) => new(new Handler(r =>
        r.RequestUri!.AbsolutePath == "/api/menu" ? Json(menu()) : Json(Array.Empty<object>())))
    { BaseAddress = new Uri("http://fixture.invalid") };

    private static readonly UserSummaryDto Cashier1 = new("u", "كاشير", "cashier", new[] { "pos" });

    private static async Task<Cashier.ViewModels.CashierViewModel> TillAsync(Func<MenuResponse> menu)
    {
        var vm = new Cashier.Services.AppSession(new Cashier.Services.ApiClient(Server(menu))) { CurrentUser = Cashier1, ShiftId = "s" }.GetCashier(new());
        await vm.LoadMenuAsync();
        return vm;
    }

    private static async Task<CallCenter.ViewModels.CallCenterViewModel> DeskAsync(Func<MenuResponse> menu)
    {
        var vm = new CallCenter.ViewModels.CallCenterViewModel(
            new CallCenter.Services.AppSession(new CallCenter.Services.ApiClient(Server(menu))) { CurrentUser = Cashier1, ShiftId = "s" }, new());
        vm.IsShiftOpen = true;
        await vm.RetryLoadMenuCommand.ExecuteAsync(null);
        return vm;
    }

    private static List<NotifyCollectionChangedEventArgs> Watch(params INotifyCollectionChanged[] lists)
    {
        var events = new List<NotifyCollectionChangedEventArgs>();
        foreach (var list in lists) list.CollectionChanged += (_, e) => events.Add(e);
        return events;
    }

    [Fact]
    public async Task Till_the_same_menu_leaves_every_card_and_section_as_it_is()
    {
        var vm = await TillAsync(() => Menu());
        vm.SelectedCategory = vm.Categories.Single(c => c.Id == "c1");
        var cards = vm.VisibleProducts.ToList();
        var chips = vm.CategoryTiles.ToList();
        var events = Watch(vm.VisibleProducts, vm.CategoryTiles, vm.Categories);
        var selectionChanges = 0;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.SelectedCategory)) selectionChanges++; };

        await vm.RefreshMenuQuietlyCommand.ExecuteAsync(null);

        Assert.Empty(events);
        Assert.Equal(0, selectionChanges);
        Assert.Equal(cards, vm.VisibleProducts);       // the very same card objects
        Assert.Equal(chips, vm.CategoryTiles);
    }

    [Fact]
    public async Task Till_a_new_price_replaces_only_that_items_card()
    {
        var price = 9_000L;
        var vm = await TillAsync(() => Menu(price));
        vm.SelectedCategory = vm.Categories.Single(c => c.Id == "c1");
        var liver = vm.VisibleProducts.Single(t => t.Product.Id == "liver");
        var meals = vm.CategoryTiles.Single(t => t.Category.Id == "c2");

        price = 9_500;                                  // the owner changes one price while the till is open
        await vm.RefreshMenuQuietlyCommand.ExecuteAsync(null);

        Assert.Equal("c1", vm.SelectedCategory!.Id);
        Assert.Equal(9_500, vm.VisibleProducts.Single(t => t.Product.Id == "kofta").Product.BasePricePiastres);
        Assert.Same(liver, vm.VisibleProducts.Single(t => t.Product.Id == "liver"));
        Assert.Same(meals, vm.CategoryTiles.Single(t => t.Category.Id == "c2"));
        Assert.True(vm.CategoryTiles.Single(t => t.Category.Id == "c1").IsSelected);
        Assert.Equal(1, vm.CategoryTiles.Count(t => t.IsSelected));
    }

    [Fact]
    public async Task Till_a_card_still_counts_what_is_in_the_order_after_a_change()
    {
        var price = 9_000L;
        var vm = await TillAsync(() => Menu(price));
        vm.SelectedCategory = vm.Categories.Single(c => c.Id == "c1");
        vm.SelectProductCommand.Execute(vm.VisibleProducts.Single(t => t.Product.Id == "kofta").Product);

        price = 9_500;
        await vm.RefreshMenuQuietlyCommand.ExecuteAsync(null);

        Assert.Equal(1, vm.VisibleProducts.Single(t => t.Product.Id == "kofta").InOrder.Count);
    }

    // Owner, 2026-12-27: «لو السعر اتغير يختفي و يتحط الجديد» - the card and its section chip stay; only the price on it changes.
    [Fact]
    public async Task Till_a_new_price_changes_only_the_price_on_the_same_card()
    {
        var price = 9_000L;
        var vm = await TillAsync(() => Menu(price));
        vm.SelectedCategory = vm.Categories.Single(c => c.Id == "c1");
        var kofta = vm.VisibleProducts.Single(t => t.Product.Id == "kofta");
        var chip = vm.CategoryTiles.Single(t => t.Category.Id == "c1");
        var changed = new List<string?>();
        kofta.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        var events = Watch(vm.VisibleProducts, vm.CategoryTiles);

        price = 9_500;
        await vm.RefreshMenuQuietlyCommand.ExecuteAsync(null);

        Assert.Empty(events);
        Assert.Same(kofta, vm.VisibleProducts.Single(t => t.Product.Id == "kofta"));
        Assert.Same(chip, vm.CategoryTiles.Single(t => t.Category.Id == "c1"));
        Assert.Equal("95.00 ج", kofta.StartingPriceDisplay);
        Assert.Contains(nameof(kofta.StartingPriceDisplay), changed);
        Assert.DoesNotContain(nameof(kofta.ImageUri), changed);
        Assert.DoesNotContain(nameof(kofta.Offers), changed);
        Assert.True(chip.IsSelected);
    }

    [Fact]
    public async Task Call_center_a_new_price_changes_only_the_price_on_the_same_card()
    {
        var price = 9_000L;
        var vm = await DeskAsync(() => Menu(price));
        vm.SelectedCategory = vm.Categories.Single(c => c.Id == "c1");
        var kofta = vm.VisibleProducts.Single(t => t.Product.Id == "kofta");
        var chip = vm.CategoryTiles.Single(t => t.Category.Id == "c1");
        var changed = new List<string?>();
        kofta.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        var events = Watch(vm.VisibleProducts, vm.CategoryTiles);

        price = 9_500;
        await vm.RefreshMenuQuietlyCommand.ExecuteAsync(null);

        Assert.Empty(events);
        Assert.Same(kofta, vm.VisibleProducts.Single(t => t.Product.Id == "kofta"));
        Assert.Same(chip, vm.CategoryTiles.Single(t => t.Category.Id == "c1"));
        Assert.Equal("95.00 ج", kofta.StartingPriceDisplay);
        Assert.Contains(nameof(kofta.StartingPriceDisplay), changed);
        Assert.True(chip.IsSelected);
    }

    [Fact]
    public async Task Call_center_the_same_menu_leaves_every_card_and_section_as_it_is()
    {
        var vm = await DeskAsync(() => Menu());
        vm.SelectedCategory = vm.Categories.Single(c => c.Id == "c1");
        var cards = vm.VisibleProducts.ToList();
        var chips = vm.CategoryTiles.ToList();
        var events = Watch(vm.VisibleProducts, vm.CategoryTiles, vm.Categories);

        await vm.RefreshMenuQuietlyCommand.ExecuteAsync(null);

        Assert.Empty(events);
        Assert.Equal(cards, vm.VisibleProducts);
        Assert.Equal(chips, vm.CategoryTiles);
    }

    [Fact]
    public async Task Call_center_a_new_price_replaces_only_that_items_card()
    {
        var price = 9_000L;
        var vm = await DeskAsync(() => Menu(price));
        vm.SelectedCategory = vm.Categories.Single(c => c.Id == "c1");
        var liver = vm.VisibleProducts.Single(t => t.Product.Id == "liver");

        price = 9_500;
        await vm.RefreshMenuQuietlyCommand.ExecuteAsync(null);

        Assert.Equal(9_500, vm.VisibleProducts.Single(t => t.Product.Id == "kofta").Product.BasePricePiastres);
        Assert.Same(liver, vm.VisibleProducts.Single(t => t.Product.Id == "liver"));
        Assert.True(vm.CategoryTiles.Single(t => t.Category.Id == "c1").IsSelected);
    }
}
