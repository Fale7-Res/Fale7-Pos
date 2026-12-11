using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using Falah.Application.Delivery;
using Falah.Application.Menu;
using Falah.Application.Orders;

namespace Falah.Client.Ordering;

/// <summary>One line of the order being edited.</summary>
public sealed partial class EditLine : ObservableObject
{
    public required string ProductId { get; init; }
    public string? VariantId { get; init; }
    public required string Name { get; init; }
    public string? VariantName { get; init; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotes))]
    private string? _notes;
    public long UnitPricePiastres { get; init; }
    /// <summary>Review 2026-11-28: the offer or gift the line was sold under - sent back, so the line keeps its price.</summary>
    public string? PriceRuleId { get; init; }
    public string? PriceRuleName { get; init; }

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(LineTotalDisplay))] private int _quantity;

    public string Display => (VariantName is { Length: > 0 } v ? $"{Name} - {v}" : Name)
        + (PriceRuleName is { Length: > 0 } offer ? $" ({offer})" : "");
    public bool HasNotes => !string.IsNullOrWhiteSpace(Notes);
    public string LineTotalDisplay => $"{UnitPricePiastres * Quantity / 100m:0.##} ج";
}

/// <summary>Something on the menu that can be added: a product, or one of its sizes.</summary>
public sealed record MenuChoice(string ProductId, string? VariantId, string Display, long PricePiastres)
{
    public string PriceDisplay => $"{PricePiastres / 100m:0.##} ج";
}

/// <summary>
/// Owner, restaurant trial 2026-11-27: a delivery order still at the restaurant is edited in a dialog - its lines,
/// items added from the menu and taken off - and the whole new list is sent (POST /api/orders/amend-delivery). The
/// server prices it and keeps the number; the total shown here is the items at today's menu prices, for the operator.
/// Shared by the cashier's and the call center's delivery screens.
/// </summary>
public sealed partial class OrderEditDraft : ObservableObject
{
    private readonly IReadOnlyList<MenuChoice> _menu;
    private readonly string _original;

    private OrderEditDraft(IEnumerable<EditLine> lines, IReadOnlyList<MenuChoice> menu, OrderDetailsDto order,
        IReadOnlyList<DeliveryServiceDto>? services)
    {
        foreach (var line in lines) Track(line);
        _menu = menu;
        DeliveryArea = order.DeliveryArea ?? "";
        DeliveryStreet = order.DeliveryStreet ?? "";
        DeliveryBuilding = order.DeliveryBuilding ?? "";
        DeliveryFloor = order.DeliveryFloor ?? "";
        DeliveryApartment = order.DeliveryApartment ?? "";
        DeliveryLandmark = order.DeliveryLandmark ?? "";
        DeliveryNotes = order.DeliveryNotes ?? "";
        OriginalDeliveryServiceId = order.DeliveryServiceId;
        DeliveryServiceId = order.DeliveryServiceId;
        foreach (var service in services ?? Array.Empty<DeliveryServiceDto>()) DeliveryServices.Add(service);
        if (!string.IsNullOrWhiteSpace(order.DeliveryServiceId) && DeliveryServices.All(s => s.Id != order.DeliveryServiceId))
            DeliveryServices.Add(new DeliveryServiceDto(order.DeliveryServiceId, order.DeliveryServiceName ?? "خدمة سابقة",
                order.DeliveryFeePiastres, false, "", order.CreatedAtUtc));
        OriginalDeliveryFeePiastres = order.DeliveryFeePiastres;
        ServiceQuery = DeliveryServices.FirstOrDefault(s => s.Id == DeliveryServiceId)?.Name ?? "";
        _original = Signature();
    }

    public static OrderEditDraft From(OrderDetailsDto order, MenuResponse menu, IReadOnlyList<DeliveryServiceDto>? services = null)
    {
        var choices = menu.Categories.SelectMany(c => c.Products).Where(p => p.IsAvailable)
            .SelectMany(p => p.Variants.Count > 0
                ? p.Variants.Select(v => new MenuChoice(p.Id, v.Id, $"{p.Name} - {v.Name}", v.PricePiastres))
                : new[] { new MenuChoice(p.Id, null, p.Name, p.BasePricePiastres) })
            .ToList();
        // A line sold under an offer or a gift keeps its price; any other is charged at today's menu price.
        var lines = order.Items.Where(i => i.ProductId is not null).Select(i => new EditLine
        {
            ProductId = i.ProductId!, VariantId = i.VariantId, Name = i.ProductName, VariantName = i.VariantName, Notes = i.Notes,
            PriceRuleId = i.PriceRuleId, PriceRuleName = i.PriceRuleId is null ? null : i.PriceRuleName,
            UnitPricePiastres = i.PriceRuleId is not null ? i.UnitPricePiastres
                : choices.FirstOrDefault(c => c.ProductId == i.ProductId && c.VariantId == i.VariantId)?.PricePiastres ?? i.UnitPricePiastres,
            Quantity = i.Quantity,
        });
        return new OrderEditDraft(lines, choices, order, services);
    }

    public ObservableCollection<EditLine> Lines { get; } = new();
    public ObservableCollection<MenuChoice> Results { get; } = new();
    public ObservableCollection<DeliveryServiceDto> DeliveryServices { get; } = new();

    public string? OriginalDeliveryServiceId { get; }
    public long OriginalDeliveryFeePiastres { get; }
    public long SelectedDeliveryFeePiastres
    {
        get
        {
            if (DeliveryServiceId == OriginalDeliveryServiceId) return OriginalDeliveryFeePiastres;
            var selected = DeliveryServices.FirstOrDefault(s => s.Id == DeliveryServiceId);
            return selected is null ? OriginalDeliveryFeePiastres : selected.FeePiastres ?? 0;
        }
    }
    public string DeliveryFeeDisplay => $"{SelectedDeliveryFeePiastres / 100m:0.##} ج";

    // Owner, 2026-12-08: the service is searched by typing (some 350 of them), as on the new-order screen.
    /// <summary>The text in the service search box: the chosen service's name, or what is being typed.</summary>
    [ObservableProperty] private string _serviceQuery = "";
    public ObservableCollection<DeliveryServiceDto> ServiceSuggestions { get; } = new();

    /// <summary>What the person typed: the services that match, best first; a whole name typed chooses that service.</summary>
    public void SearchServices(string? text)
    {
        ServiceQuery = text ?? "";
        ServiceSuggestions.Clear();
        foreach (var s in DeliveryServiceSearch.Find(DeliveryServices, ServiceQuery)) ServiceSuggestions.Add(s);
        if (DeliveryServiceSearch.Exact(DeliveryServices, ServiceQuery) is { } exact) DeliveryServiceId = exact.Id;
    }

    public void ChooseService(DeliveryServiceDto service)
    {
        DeliveryServiceId = service.Id;
        ServiceQuery = service.Name;
    }

    [ObservableProperty] private string _search = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsChanged))] private string _deliveryArea = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsChanged))] private string _deliveryStreet = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsChanged))] private string _deliveryBuilding = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsChanged))] private string _deliveryFloor = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsChanged))] private string _deliveryApartment = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsChanged))] private string _deliveryLandmark = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsChanged))] private string _deliveryNotes = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsChanged), nameof(SelectedDeliveryFeePiastres), nameof(DeliveryFeeDisplay))]
    private string? _deliveryServiceId;

    partial void OnSearchChanged(string value)
    {
        Results.Clear();
        var text = value.Trim();
        if (text.Length == 0) return;
        foreach (var choice in _menu.Where(c => c.Display.Contains(text, StringComparison.OrdinalIgnoreCase)).Take(30)) Results.Add(choice);
    }

    public long ItemsPiastres => Lines.Sum(l => l.UnitPricePiastres * l.Quantity);
    public string ItemsDisplay => $"{ItemsPiastres / 100m:0.##} ج";
    public bool IsChanged => Signature() != _original;
    public bool IsEmpty => Lines.Count == 0;

    public void Add(MenuChoice choice)
    {
        // Added from the menu at its price: never folded into a line sold under an offer or a gift.
        var existing = Lines.FirstOrDefault(l => l.ProductId == choice.ProductId && l.VariantId == choice.VariantId && !l.HasNotes && l.PriceRuleId is null);
        if (existing is not null) { existing.Quantity++; return; }
        var dash = choice.VariantId is null ? -1 : choice.Display.LastIndexOf(" - ", StringComparison.Ordinal);
        Track(new EditLine
        {
            ProductId = choice.ProductId, VariantId = choice.VariantId,
            Name = dash > 0 ? choice.Display[..dash] : choice.Display, VariantName = dash > 0 ? choice.Display[(dash + 3)..] : null,
            UnitPricePiastres = choice.PricePiastres, Quantity = 1, Notes = null,
        });
        Changed();
    }

    public void Increase(EditLine line) => line.Quantity++;

    public void Decrease(EditLine line)
    {
        if (line.Quantity > 1) line.Quantity--;
        else Remove(line);
    }

    public void Remove(EditLine line)
    {
        line.PropertyChanged -= OnLineChanged;
        Lines.Remove(line);
        Changed();
    }

    public IReadOnlyList<CheckoutItemRequest> ToItems() =>
        Lines.Select(l => new CheckoutItemRequest(l.ProductId, l.VariantId, l.Quantity, l.PriceRuleId, l.Notes)).ToList();

    public DeliveryOrderAddressUpdate ToAddressUpdate() => new(
        NullIfBlank(DeliveryArea), NullIfBlank(DeliveryStreet), NullIfBlank(DeliveryBuilding), NullIfBlank(DeliveryFloor),
        NullIfBlank(DeliveryApartment), NullIfBlank(DeliveryLandmark), NullIfBlank(DeliveryNotes));

    private void Track(EditLine line)
    {
        line.PropertyChanged += OnLineChanged;
        Lines.Add(line);
    }

    private void OnLineChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => Changed();

    private void Changed()
    {
        OnPropertyChanged(nameof(ItemsPiastres)); OnPropertyChanged(nameof(ItemsDisplay));
        OnPropertyChanged(nameof(IsChanged)); OnPropertyChanged(nameof(IsEmpty));
    }

    private string Signature() => JsonSerializer.Serialize(new
    {
        Lines = Lines.Select(l => new { l.ProductId, l.VariantId, l.Notes, l.PriceRuleId, l.Quantity })
            .OrderBy(l => l.ProductId, StringComparer.Ordinal).ThenBy(l => l.VariantId, StringComparer.Ordinal)
            .ThenBy(l => l.Notes, StringComparer.Ordinal).ThenBy(l => l.PriceRuleId, StringComparer.Ordinal),
        Address = ToAddressUpdate(),
        DeliveryServiceId,
    });

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
