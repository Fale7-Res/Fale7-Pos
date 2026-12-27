using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Falah.Application.Menu;
using Falah.Client.CallCenterWinUI.Models;
using Falah.Client.CallCenterWinUI.Services;
using Falah.Client.Ordering;

namespace Falah.Client.CallCenterWinUI.ViewModels;

/// <summary>
/// The Call Center order-intake screen. Every write (customer upsert, checkout, print job) goes
/// through ApiClient/Falah.Server - this class never computes a price, a total, an order number, or
/// a delivery fee on its own; it only displays what the server/menu snapshot said. Scope is
/// deliberately phone/delivery intake only (see docs/IMPLEMENTATION_MATRIX.md row 9 and
/// docs/UI_TAKEOVER_AUDIT.md's Call Center row): this station has no drawer or shift of its own, and
/// every order it creates is OrderType.Delivery against whichever single shift is currently open
/// system-wide.
/// </summary>
public partial class CallCenterViewModel : ObservableObject
{
    private readonly AppSession _session;
    private readonly HeaderViewModel _header;
    private Falah.Domain.Financial.TaxRule? _taxRule;

    public CallCenterViewModel(AppSession session, HeaderViewModel header)
    {
        _session = session;
        _header = header;
        OwnerUserId = session.CurrentUser?.Id ?? "";
        Cart.CollectionChanged += (_, _) =>
        {
            RecomputeCartTotals();
            // Audit 2026-11-25 U25: "السلة فارغة" stayed on screen after items were added.
            if (Cart.Count > 0 && CheckoutError == EmptyCartMessage) CheckoutError = null;
        };
        // An operation that was still in flight when this station last stopped comes back here, so
        // the desk offers the same retry it would have offered had the process survived.
        RecoverPendingOperations();
    }

    public string CurrentUserName => _session.CurrentUser?.Name ?? "";

    /// <summary>Runs once right after login: discovers the currently open shift (this station has
    /// none of its own) and loads the menu. Both are independent of each other, so a menu-load
    /// failure doesn't hide a "no shift open" state or vice versa.</summary>
    public async Task InitializeAsync()
    {
        if (IsInitializing) return;
        IsInitializing = true;
        try
        {
            await RefreshShiftAsync();

            // Restaurant identity comes from real Settings, not a hardcoded client string - the same
            // source the Cashier station reads, so both stations always show one identity.
            var settings = await _session.Api.GetSettingsAsync();
            if (settings.Success && settings.Value is not null) _header.SetIdentity(settings.Value.RestaurantName);

            await LoadMenuAsync();
            await LoadDeliveryServicesAsync();
        }
        finally { IsInitializing = false; }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRegisterOrder))]
    private bool _isShiftOpen;
    [ObservableProperty] private string? _shiftError;

    [RelayCommand]
    private async Task RefreshShiftAsync()
    {
        var found = await _session.RefreshCurrentShiftAsync();
        IsShiftOpen = found;
        ShiftError = found ? null : "لا توجد وردية مفتوحة حاليًا - لا يمكن تسجيل طلبات حتى يفتح الكاشير ورديته.";
        _header.Refresh();
    }

    // ---------------- Menu browsing ----------------

    [ObservableProperty] private bool _isLoadingMenu;
    [ObservableProperty] private string? _menuError;
    public ObservableCollection<MenuCategoryDto> Categories { get; } = new();
    public ObservableCollection<CategoryTile> CategoryTiles { get; } = new();

    [ObservableProperty] private MenuCategoryDto? _selectedCategory;
    [ObservableProperty] private string _searchQuery = string.Empty;
    public ObservableCollection<ProductTile> VisibleProducts { get; } = new();

    partial void OnSelectedCategoryChanged(MenuCategoryDto? value)
    {
        RefreshVisibleProducts();
        MarkSelectedTile();
    }

    partial void OnSearchQueryChanged(string value) => RefreshVisibleProducts();

    /// <summary>The synthetic "best sellers" category, or null when there is no sales history to
    /// rank by - in which case no chip appears at all, rather than an empty one.</summary>
    private MenuCategoryDto? _bestSellers;
    private HashSet<string> _bestSellerIds = new(StringComparer.Ordinal);

    private MenuCategoryDto? BuildBestSellers(IReadOnlyList<string> productIds)
    {
        if (productIds.Count == 0) return null;
        var byId = Categories.SelectMany(c => c.Products).GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.First());
        // The server's ranking order is the point; the menu's own order would defeat it.
        var products = productIds.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
        return products.Count == 0 ? null : new MenuCategoryDto("__best_sellers", "الأكثر مبيعًا", "🔥", products);
    }

    private void RefreshVisibleProducts()
    {
        IEnumerable<MenuProductDto> source = string.IsNullOrWhiteSpace(SearchQuery)
            ? SelectedCategory?.Products ?? Enumerable.Empty<MenuProductDto>()
            : Categories.SelectMany(c => c.Products).Where(p => p.Name.Contains(SearchQuery, StringComparison.CurrentCultureIgnoreCase));
        // A search spans categories, so the icon a product falls back to is looked up from the
        // category it actually belongs to, not from whichever one happens to be selected.
        var iconByProduct = Categories
            .SelectMany(c => c.Products.Select(p => (p.Id, c.Icon, c.Name)))
            .GroupBy(x => x.Id).ToDictionary(g => g.Key, g => (g.First().Icon, g.First().Name));
        var fresh = source.Select(p => new ProductTile(
                p,
                OffersFor(p).Select(o => new OfferChoice(p, o)).ToList(),
                _session.Api.ProductImageUri(p.Id, p.ImageVersion),
                iconByProduct.TryGetValue(p.Id, out var section) ? section.Icon : null,
                _bestSellerIds.Contains(p.Id), section.Name)).ToList();   // owner, 2026-12-08: the card is marked as on the till
        // Owner, 2026-12-26: a card whose item did not change stays the same card - the screen does not redraw it.
        // Owner, 2026-12-27: and an item that changed keeps its card too - only its price, name, photo or sizes change on it.
        CollectionSync.Sync(VisibleProducts, CollectionSync.Refresh(VisibleProducts, fresh, t => t.Product.Id, (kept, read) => kept.TakeFrom(read)));
        RefreshInOrder();
        OnPropertyChanged(nameof(HasNoResults));
    }


    private void MarkSelectedTile()
    {
        foreach (var tile in CategoryTiles) tile.IsSelected = tile.Category.Id == SelectedCategory?.Id;
    }

    /// <summary>The menu and taxes last put on screen; the minute check that brings the same answer changes nothing.</summary>
    private string? _menuFingerprint;

    public bool HasNoResults => !IsLoadingMenu && MenuError is null && VisibleProducts.Count == 0;

    [RelayCommand]
    private Task RetryLoadMenuAsync() => LoadMenuAsync();

    private Task LoadMenuAsync() => LoadMenuAsync(quiet: false);

    /// <summary>Quiet (the minute refresh, owner 2026-11-25): no loading state, a failure keeps the menu already shown,
    /// and the section on screen stays selected.</summary>
    private async Task LoadMenuAsync(bool quiet)
    {
        var keepCategoryId = quiet ? SelectedCategory?.Id : null;
        if (!quiet)
        {
            IsLoadingMenu = true;
            MenuError = null;
            OnPropertyChanged(nameof(HasNoResults));
        }
        try
        {
            var result = await _session.Api.GetMenuAsync();
            if (!result.Success || result.Value is null)
            {
                if (!quiet) MenuError = result.Error ?? "تعذر تحميل المنيو.";
                return;
            }
            var taxes = await _session.Api.GetTaxRulesAsync();
            if (!taxes.Success || taxes.Value is null)
            {
                if (!quiet) MenuError = taxes.Error ?? "تعذر تحميل الضريبة.";
                return;
            }
            // Owner, 2026-12-26 («الريلود المفاجئ»): the same answer as the one on screen changes nothing on screen.
            var fingerprint = CollectionSync.Fingerprint(result.Value) + CollectionSync.Fingerprint(taxes.Value);
            if (quiet && fingerprint == _menuFingerprint) return;
            _menuFingerprint = fingerprint;
            _giftOffers = result.Value.GiftOffers ?? Array.Empty<MenuGiftOfferDto>();
            var tax = taxes.Value.FirstOrDefault(t => t.Enabled);
            _taxRule = tax is null ? null : new(tax.Id, tax.Name, tax.RateBasisPoints,
                tax.Mode == "Inclusive" ? Falah.Domain.Financial.TaxMode.Inclusive : Falah.Domain.Financial.TaxMode.Exclusive, tax.Enabled);
            RecomputeCartTotals();
            // A section whose items did not change keeps its object, so its chip and cards stay as they are.
            CollectionSync.Sync(Categories, CollectionSync.Reuse(Categories, result.Value.Categories, CollectionSync.Fingerprint));

            // Same shortcut the till shows, from the same server-computed ranking - the two stations
            // sell the same menu, and a chip that appeared on one and not the other read as a fault.
            // Deliberately NOT added to Categories: its products already belong to real categories,
            // so putting it there would make each of them appear twice in a search.
            var bestSellerIds = result.Value.BestSellerProductIds ?? Array.Empty<string>();
            _bestSellers = BuildBestSellers(bestSellerIds);
            _bestSellerIds = bestSellerIds.ToHashSet(StringComparer.Ordinal);
            var tiles = Categories.Select(c => new CategoryTile(c)).ToList();
            if (_bestSellers is not null) tiles.Insert(0, new CategoryTile(_bestSellers));
            // Owner, 2026-12-27: a section whose items changed keeps its chip; the chip takes the section as now read.
            CollectionSync.Sync(CategoryTiles, CollectionSync.Refresh(CategoryTiles, tiles, t => t.Category.Id, (kept, read) => kept.Category = read.Category));
            _bestSellers = CategoryTiles.FirstOrDefault(t => t.Category.Id == "__best_sellers")?.Category;

            SelectedCategory = (keepCategoryId is null ? null
                : keepCategoryId == "__best_sellers" ? _bestSellers : Categories.FirstOrDefault(c => c.Id == keepCategoryId))
                ?? _bestSellers ?? Categories.FirstOrDefault();
            RefreshVisibleProducts();
            MarkSelectedTile();
            ReconcileGifts();
        }
        finally
        {
            if (!quiet) IsLoadingMenu = false;
            OnPropertyChanged(nameof(HasNoResults));
        }
    }

    [RelayCommand]
    private void SelectCategory(CategoryTile tile) => SelectedCategory = tile.Category;

    // ---------------- Variant picker ----------------

    [ObservableProperty] private MenuProductDto? _variantPickerProduct;
    public bool IsVariantPickerOpen => VariantPickerProduct is not null;
    partial void OnVariantPickerProductChanged(MenuProductDto? value) => OnPropertyChanged(nameof(IsVariantPickerOpen));

    [RelayCommand]
    private void SelectProduct(MenuProductDto product)
    {
        if (!CanEditOperation || !product.IsAvailable) return;
        if (product.Variants.Count > 1) { VariantPickerProduct = product; return; }
        AddToCart(product, product.Variants.Count == 1 ? product.Variants[0] : null, null);
    }

    [RelayCommand]
    private void SelectOffer(OfferChoice choice)
    {
        if (choice.Product.Variants.Count > 1)
        {
            VariantPickerProduct = choice.Product;
            PendingOffer = choice.Offer;
            return;
        }
        AddToCart(choice.Product, choice.Product.Variants.Count == 1 ? choice.Product.Variants[0] : null, choice.Offer.Id);
    }

    [ObservableProperty] private MenuOfferDto? _pendingOffer;
    public bool HasPendingOffer => PendingOffer is not null;
    public string? PendingOfferBanner => PendingOffer is null ? null
        : PendingOffer.Kind switch
        {
            "ItemPercent" or "CategoryPercent" => $"🎁 {PendingOffer.Name} — خصم {PendingOffer.PercentBasisPoints / 100m:0.##}% على الحجم اللي تختاره",
            "CategoryAmount" => $"🎁 {PendingOffer.Name} — {PendingOffer.AmountOffPiastres / 100m:0.##} ج أقل من سعر الحجم اللي تختاره",
            _ => $"🎁 {PendingOffer.Name} — السعر الثابت {PendingOffer.FixedPricePiastres / 100m:0.00} ج بغض النظر عن الاختيار",
        };
    partial void OnPendingOfferChanged(MenuOfferDto? value)
    {
        OnPropertyChanged(nameof(HasPendingOffer));
        OnPropertyChanged(nameof(PendingOfferBanner));
    }

    [RelayCommand]
    private void SelectVariant(MenuVariantDto variant)
    {
        if (VariantPickerProduct is null) return;
        AddToCart(VariantPickerProduct, variant, PendingOffer?.Id);
        VariantPickerProduct = null;
        PendingOffer = null;
    }

    [RelayCommand]
    private void CloseVariantPicker() { VariantPickerProduct = null; PendingOffer = null; }

    private void AddToCart(MenuProductDto product, MenuVariantDto? variant, string? offerId)
    {
        if (!CanEditOperation || !product.IsAvailable) return;
        var offer = offerId is null ? null : product.ApplicableOffers.FirstOrDefault(o => o.Id == offerId);
        var listPrice = variant?.PricePiastres ?? product.BasePricePiastres;
        var unitPrice = offer is null ? listPrice : offer.UnitPriceFor(listPrice);
        // Owner 2026-11-17: the same item tapped again raises its quantity; a line with its own note stays apart.
        var same = Cart.FirstOrDefault(l => l.ProductId == product.Id && l.VariantId == variant?.Id && !l.IsGift
            && l.AppliedOfferId == offer?.Id && string.IsNullOrWhiteSpace(l.Notes));
        if (same is not null) { same.Quantity++; RecomputeCartTotals(); return; }
        Cart.Add(new CartLine
        {
            ProductId = product.Id,
            VariantId = variant?.Id,
            ProductName = product.Name,
            VariantName = variant?.Name,
            SendToGrill = product.SendToGrill,
            UnitPricePiastres = unitPrice,
            AppliedOfferId = offer?.Id,
            AppliedOfferName = offer?.Name,
        });
    }

    // ---------------- Cart ----------------

    public ObservableCollection<CartLine> Cart { get; } = new();

    [ObservableProperty] private long _cartSubtotalPiastres;
    public string CartSubtotalDisplay => $"{CartSubtotalPiastres / 100m:0.00} ج";

    private void RecomputeCartTotals()
    {
        CartSubtotalPiastres = Cart.Sum(l => l.LineTotalPiastres);
        OnPropertyChanged(nameof(CartSubtotalDisplay));
        OnPropertyChanged(nameof(GrandTotalDisplay));
        OnPropertyChanged(nameof(GrandTotalPiastres));
        OnPropertyChanged(nameof(CartItemCount));
        RefreshBasketTabs();
        RefreshInOrder();
        // Owner, 2026-11-25: a gift follows the total.
        ReconcileGifts();
    }

    /// <summary>The number each product card carries.</summary>
    private void RefreshInOrder()
    {
        var counts = Cart.GroupBy(l => l.ProductId).ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
        foreach (var tile in VisibleProducts) tile.InOrder.Count = counts.GetValueOrDefault(tile.Product.Id);
    }

    public int CartItemCount => Cart.Sum(l => l.Quantity);

    /// <summary>Informational estimate only - the server is the sole authority on what a checkout
    /// actually costs. Delivery fee is whatever the selected DeliveryService's own FeePiastres is,
    /// never computed here.</summary>
    public long GrandTotalPiastres
    {
        get
        {
            var deliveryFee = DeliveryFeePiastres;
            var taxed = Falah.Domain.Financial.TaxEngine.Calculate(Falah.Domain.Common.Money.FromPiastres(CartSubtotalPiastres), _taxRule);
            var total = taxed.Final.Piastres + deliveryFee;
            return total > 0 ? total : 0;
        }
    }

    public string GrandTotalDisplay => $"{GrandTotalPiastres / 100m:0.00} ج";

    [RelayCommand]
    private void IncreaseQuantity(CartLine line) { if (!CanEditOperation) return; line.Quantity++; RecomputeCartTotals(); }

    [RelayCommand]
    private void DecreaseQuantity(CartLine line)
    {
        if (!CanEditOperation) return;
        if (line.Quantity > 1) line.Quantity--; else Cart.Remove(line);
        RecomputeCartTotals();
    }

    [RelayCommand]
    private void RemoveLine(CartLine line) { if (!CanEditOperation) return; Cart.Remove(line); RecomputeCartTotals(); }

    public void AppendNoteText(CartLine line, string note)
    {
        if (!CanEditOperation) return;
        if (string.IsNullOrWhiteSpace(line.Notes)) { line.Notes = note; return; }
        // A chip adds its note once: a double tap on the touch till must not print "حار، حار" for the kitchen.
        if (line.Notes.Split('،').Any(part => part.Trim() == note)) return;
        line.Notes = $"{line.Notes.TrimEnd()}، {note}";
    }

    /// <summary>Asks before throwing away a phone order: one tap on the small link used to clear the items
    /// and the caller's name, phone and address together. Nothing to lose, nothing to ask.</summary>
    [ObservableProperty] private bool _isClearOrderOpen;

    [RelayCommand]
    private void RequestClearOrder()
    {
        if (!CanEditOperation) return;
        if (Cart.Count == 0 && string.IsNullOrWhiteSpace(CustomerPhone) && string.IsNullOrWhiteSpace(CustomerName)) { ClearOrder(); return; }
        IsClearOrderOpen = true;
    }

    [RelayCommand] private void CancelClearOrder() => IsClearOrderOpen = false;

    [RelayCommand]
    private void ConfirmClearOrder()
    {
        if (!CanEditOperation) return;
        ClearOrder();
        IsClearOrderOpen = false;
    }

    [RelayCommand]
    private void ClearOrder()
    {
        if (!CanEditOperation) return;
        Cart.Clear();
        RecomputeCartTotals();
        ResetCustomerAndDelivery();
        CurrentCheckoutRequestId = null;
        CheckoutError = null;
        LastCheckoutResult = null;
    }
}
