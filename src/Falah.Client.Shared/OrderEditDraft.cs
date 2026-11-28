using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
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
    public string? Notes { get; init; }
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

    private OrderEditDraft(IEnumerable<EditLine> lines, IReadOnlyList<MenuChoice> menu)
    {
        foreach (var line in lines) Track(line);
        _menu = menu;
        _original = Signature();
    }

    public static OrderEditDraft From(OrderDetailsDto order, MenuResponse menu)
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
        return new OrderEditDraft(lines, choices);
    }

    public ObservableCollection<EditLine> Lines { get; } = new();
    public ObservableCollection<MenuChoice> Results { get; } = new();

    [ObservableProperty] private string _search = "";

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
            UnitPricePiastres = choice.PricePiastres, Quantity = 1,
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

    private string Signature() => string.Join("|", Lines.Select(l => $"{l.ProductId}/{l.VariantId}/{l.Notes}/{l.PriceRuleId}/{l.Quantity}").OrderBy(s => s, StringComparer.Ordinal));
}
