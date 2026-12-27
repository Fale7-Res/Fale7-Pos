using CommunityToolkit.Mvvm.ComponentModel;
using Falah.Application.Menu;
using Falah.Client.Design;

namespace Falah.Client.CashierWinUI.Models;

/// <summary>Pre-pairs a product with its currently-applicable offers so the view never has to walk
/// back up a nested items list to find "which product does this offer button belong to" - that
/// pairing is decided once here, in C#, instead of via fragile ancestor lookups in the view.</summary>
public sealed record OfferChoice(MenuProductDto Product, MenuOfferDto Offer)
{
    /// <summary>What a screen reader and UI Automation call the offer pill: what is printed on it.</summary>
    public override string ToString() => $"{Offer.Name} {Offer.PriceLabel}";
    public string AccessibleName => ToString();
}

/// <summary>One card of the menu. Owner, 2026-12-27 («لو السعر اتغير يختفي و يتحط الجديد»): when the menu read every minute brings
/// a change to this item the card stays and <see cref="TakeFrom"/> changes only what changed on it - the price, the name, the photo,
/// the sizes or the offers.</summary>
public sealed partial class ProductTile : ObservableObject
{
    public ProductTile(MenuProductDto product, IReadOnlyList<OfferChoice> offers, Uri? imageUri = null, string? categoryIcon = null, bool isBestSeller = false, string? section = null)
    {
        _product = product; _offers = offers; _imageUri = imageUri; _categoryIcon = categoryIcon; _isBestSeller = isBestSeller; _section = section;
        _food = FoodPicture.ForItem(product.Name, section);
    }

    private MenuProductDto _product;
    private IReadOnlyList<OfferChoice> _offers;
    private Uri? _imageUri;
    private string? _categoryIcon;
    private bool _isBestSeller;
    private string? _section;
    private FoodPicture _food;

    public MenuProductDto Product => _product;
    public IReadOnlyList<OfferChoice> Offers => _offers;
    public Uri? ImageUri => _imageUri;
    public string? CategoryIcon => _categoryIcon;
    public bool IsBestSeller => _isBestSeller;
    public string? Section => _section;

    /// <summary>Brings this card to <paramref name="fresh"/> (the same item, read again), telling the screen only what changed.</summary>
    public void TakeFrom(ProductTile fresh)
    {
        var productChanged = !Same(_product, fresh._product);
        if (productChanged)
        {
            var (price, station) = (StartingPriceDisplay, StationLabel);
            _product = fresh._product;
            OnPropertyChanged(nameof(Product));
            if (price != StartingPriceDisplay) OnPropertyChanged(nameof(StartingPriceDisplay));
            if (station != StationLabel) OnPropertyChanged(nameof(StationLabel));
        }
        // An offer carries its product: a changed item gets its offers again with it, so a pill never sells the old copy.
        if (!Same(_offers.Select(o => o.Offer), fresh._offers.Select(o => o.Offer)) || productChanged && _offers.Count > 0)
        {
            _offers = fresh._offers;
            OnPropertyChanged(nameof(Offers));
        }
        if (_imageUri != fresh._imageUri) { _imageUri = fresh._imageUri; OnPropertyChanged(nameof(ImageUri)); OnPropertyChanged(nameof(HasImage)); }
        if (_categoryIcon != fresh._categoryIcon) { _categoryIcon = fresh._categoryIcon; OnPropertyChanged(nameof(CategoryIcon)); OnPropertyChanged(nameof(FallbackIcon)); }
        if (_isBestSeller != fresh._isBestSeller) { _isBestSeller = fresh._isBestSeller; OnPropertyChanged(nameof(IsBestSeller)); }
        _section = fresh._section;
        var food = FoodPicture.ForItem(_product.Name, _section);
        if (food != _food) { _food = food; OnPropertyChanged(nameof(Food)); }
    }

    private static bool Same(object a, object b) => Falah.Client.Ordering.CollectionSync.Fingerprint(a) == Falah.Client.Ordering.CollectionSync.Fingerprint(b);
    /// <summary>Whether this product has a photo. Not having one is the ordinary case, not a
    /// failure: a restaurant that has not photographed its menu still has to be able to sell from
    /// it, so the card falls back to the category's icon rather than to an empty frame. The Uri
    /// itself is turned into an image by the view - a model has no business holding a bitmap.</summary>
    public bool HasImage => ImageUri is not null;

    /// <summary>The drawing on a card with no photo (owner, 2026-12-27).</summary>
    public FoodPicture Food => _food;

    /// <summary>How many of this item are in the order on screen; the card carries the number.</summary>
    public InOrder InOrder { get; } = new();

    /// <summary>The tile's accessible name. A GridView item with no explicit name is named by its data
    /// item's ToString(); the compiler-generated record dump was being read out instead.</summary>
    public override string ToString() => $"{Product.Name}، {StartingPriceDisplay}";

    /// <summary>What the card shows in the photo's place. The category's own icon says something
    /// true about the item; a generic placeholder would say nothing.</summary>
    public string FallbackIcon => string.IsNullOrWhiteSpace(CategoryIcon) ? "🍽️" : CategoryIcon!;

    public string StartingPriceDisplay => (Product.Variants.Count > 1 ? "من " : "") +
        Services.CashInput.Display(Product.Variants.Count > 0 ? Product.Variants.Min(v => v.PricePiastres) : Product.BasePricePiastres) + " ج";

    /// <summary>Which kitchen station this item is actually routed to, from the product's real
    /// PreparationStation (the same field that decides its print job - see PrintRules). Null for
    /// items with no kitchen routing, so the card shows no badge at all rather than a decorative
    /// icon that means nothing.</summary>
    public string? StationLabel => Product.PreparationStation switch
    {
        "Grill" => "مشويات",
        "Charcoal" => "فحم",
        _ => null,
    };
}

/// <summary>How many of an item the order on screen holds; changes while the card stays.</summary>
public sealed partial class InOrder : ObservableObject
{
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasAny))] private int _count;
    public bool HasAny => Count > 0;
}

/// <summary>Wraps a category with a per-item IsSelected flag the ViewModel keeps in sync with
/// SelectedCategory. WinUI has no MultiBinding, so comparing "is this the selected category" can't
/// be done in XAML from two independent bound values - the ViewModel resolves it once instead and
/// the view just binds this single bool per tile.</summary>
public sealed partial class CategoryTile : ObservableObject
{
    public CategoryTile(MenuCategoryDto category) => _category = category;

    /// <summary>The section as last read. A read that changed its items changes it in place (owner, 2026-12-27): the chip stays.</summary>
    [ObservableProperty] private MenuCategoryDto _category;

    /// <summary>Accessible name of the category chip (was the type name).</summary>
    public override string ToString() => Category.Name;

    [ObservableProperty] private bool _isSelected;
}
