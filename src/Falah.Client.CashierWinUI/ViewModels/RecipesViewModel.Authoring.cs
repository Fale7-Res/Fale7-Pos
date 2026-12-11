using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Falah.Application.Inventory;
using Falah.Client.CashierWinUI.Services;

namespace Falah.Client.CashierWinUI.ViewModels;

/// <summary>
/// Owner, 2026-12-11: the ways IN to a cost. Before this the screen could only edit a recipe that already existed, and
/// nothing could create an ingredient or say what it costs. Three things: an ingredient with its price, a recipe for a
/// dish (or one size of it), and - for a dish nobody breaks down, a bottle of cola - one number, kept as a one-piece
/// ingredient with that price. Prices typed here are ESTIMATES: a recorded purchase invoice always wins over them.
/// </summary>
public partial class RecipesViewModel
{
    public bool CanManageIngredients => _session.HasPermission("inventory_manage");
    public bool CanStartNewRecipe => CanEditRecipes;
    public bool CanSetDirectCost => CanEditRecipes && CanManageIngredients;

    // ---------------------------------------------------------------- ingredients and their prices

    public sealed class IngredientRow
    {
        public required InventoryItemDto Item { get; init; }
        public string Name => Item.Name;
        public string PriceDisplay => Item.EstimatedUnitCostPiastres is { } price and > 0
            ? $"{CashInput.Display(price)} ج / {Item.Unit}"
            : $"بدون سعر تقديري / {Item.Unit}";
        public override string ToString() => $"{Name}، {PriceDisplay}"; // what a screen reader says for the row
    }

    public IReadOnlyList<string> IngredientUnits { get; } = new[] { "كيلو", "لتر", "قطعة" };
    public ObservableCollection<IngredientRow> IngredientRows { get; } = new();

    [ObservableProperty] private bool _isIngredientsOpen;
    [ObservableProperty] private string _ingredientListSearch = "";
    [ObservableProperty] private IngredientRow? _selectedIngredient;
    [ObservableProperty] private string _ingredientName = "";
    [ObservableProperty] private int _ingredientUnitIndex;
    [ObservableProperty] private string _ingredientPriceText = "";
    [ObservableProperty] private string? _ingredientError;
    [ObservableProperty] private string? _ingredientNote;
    [ObservableProperty] private bool _isSavingIngredient;

    /// <summary>The ingredient whose price is being set: chosen from the list, or just created and not yet priced.</summary>
    private string? _pricingIngredientId;
    private string _newIngredientRequestId = Guid.NewGuid().ToString("N");

    public bool CanNameIngredient => _pricingIngredientId is null;

    partial void OnIngredientListSearchChanged(string value) => ApplyIngredientRows();

    partial void OnSelectedIngredientChanged(IngredientRow? value)
    {
        if (value is null) return;
        _pricingIngredientId = value.Item.Id;
        IngredientName = value.Item.Name;
        var unit = IngredientUnits.ToList().IndexOf(value.Item.Unit);
        IngredientUnitIndex = Math.Max(0, unit);
        IngredientPriceText = value.Item.EstimatedUnitCostPiastres is { } price ? CashInput.Format(price) : "";
        IngredientError = IngredientNote = null;
        OnPropertyChanged(nameof(CanNameIngredient));
    }

    private void ApplyIngredientRows()
    {
        var term = IngredientListSearch.Trim();
        IngredientRows.Clear();
        foreach (var item in _allIngredients
            .Where(i => i.Active && (term.Length == 0 || i.Name.Contains(term, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(i => i.Name, StringComparer.CurrentCulture))
            IngredientRows.Add(new IngredientRow { Item = item });
    }

    [RelayCommand]
    public async Task OpenIngredientsAsync()
    {
        if (!CanManageIngredients) return;
        IsNewRecipeOpen = false;
        NewIngredient();
        IsIngredientsOpen = true;
        if (!await ReloadIngredientsAsync()) IngredientError = "تعذر تحميل قائمة الخامات.";
    }

    [RelayCommand]
    public void CloseIngredients() => IsIngredientsOpen = false;

    [RelayCommand]
    public void NewIngredient()
    {
        _pricingIngredientId = null;
        _newIngredientRequestId = Guid.NewGuid().ToString("N");
        SelectedIngredient = null;
        IngredientName = IngredientPriceText = "";
        IngredientError = IngredientNote = null;
        OnPropertyChanged(nameof(CanNameIngredient));
    }

    [RelayCommand]
    public async Task SaveIngredientAsync()
    {
        if (IsSavingIngredient || !CanManageIngredients) return;
        IngredientError = IngredientNote = null;

        var name = IngredientName.Trim();
        if (name.Length == 0) { IngredientError = "اكتب اسم الخامة."; return; }
        if (!CashInput.TryParse(IngredientPriceText, out var price) || price <= 0) { IngredientError = "اكتب سعر الوحدة بالجنيه."; return; }
        if (_pricingIngredientId is null && _allIngredients.Any(i => i.Active && string.Equals(i.Name.Trim(), name, StringComparison.OrdinalIgnoreCase)))
        {
            IngredientError = "فيه خامة بنفس الاسم. اختارها من القائمة لتعديل سعرها.";
            return;
        }

        IsSavingIngredient = true;
        try
        {
            var actor = _session.CurrentUser!.Id;
            if (_pricingIngredientId is null)
            {
                var created = await _session.Api.CreateInventoryItemAsync(new CreateInventoryItemRequest(
                    _newIngredientRequestId, name, "خامات", IngredientUnits[Math.Clamp(IngredientUnitIndex, 0, IngredientUnits.Count - 1)],
                    0, false, "Purchase", null, actor));
                if (!created.Success || created.Value is null) { IngredientError = created.Error ?? "تعذر حفظ الخامة."; return; }
                // From here a retry only sets the price: the ingredient exists.
                _pricingIngredientId = created.Value.Id;
                OnPropertyChanged(nameof(CanNameIngredient));
            }

            var priced = await _session.Api.SetEstimatedCostAsync(new SetEstimatedCostRequest(_pricingIngredientId, price, actor));
            if (!priced.Success) { IngredientError = priced.Error ?? "تعذر حفظ السعر."; return; }

            await ReloadIngredientsAsync();
            NewIngredient();
            IngredientNote = $"اتحفظ: {name}";
            await RefreshAfterCostChangeAsync();
        }
        finally { IsSavingIngredient = false; }
    }

    private async Task<bool> ReloadIngredientsAsync()
    {
        var items = await _session.Api.GetInventoryItemsAsync();
        if (!items.Success || items.Value is null) return false;
        _allIngredients.Clear();
        _allIngredients.AddRange(items.Value);
        ApplyIngredientRows();
        ApplyIngredientFilter();
        return true;
    }

    /// <summary>A price or a recipe changed: the list, the coverage line and the open dish are all stale. A recipe being
    /// written is left alone - reloading its detail would throw away what was typed.</summary>
    private async Task RefreshAfterCostChangeAsync()
    {
        if (CanViewCost) await RefreshSummaryAsync(); else await LoadWithoutCostsAsync();
        if (!IsEditing && SelectedRecipe is not null) await LoadDetailAsync();
        OnPropertyChanged(nameof(HasNoRecipes));
        OnPropertyChanged(nameof(HasNoMatches));
    }

    // ---------------------------------------------------------------- a recipe for a dish that has none

    public sealed record RecipeTarget(string ProductId, string? VariantId, string Label, long PricePiastres)
    {
        public string PriceDisplay => CashInput.Display(PricePiastres) + " ج";
        public override string ToString() => $"{Label}، {PriceDisplay}";
    }

    private readonly List<RecipeTarget> _allTargets = new();
    public ObservableCollection<RecipeTarget> RecipeTargets { get; } = new();

    [ObservableProperty] private bool _isNewRecipeOpen;
    [ObservableProperty] private string _targetSearchText = "";
    [ObservableProperty] private RecipeTarget? _selectedTarget;
    [ObservableProperty] private string _directCostText = "";
    [ObservableProperty] private string? _newRecipeError;
    [ObservableProperty] private bool _isSavingDirectCost;
    /// <summary>A recipe being written that the server does not have yet.</summary>
    [ObservableProperty] private bool _isNewRecipe;

    private RecipeTarget? _draftTarget;
    private string _draftRequestId = "";

    partial void OnTargetSearchTextChanged(string value) => ApplyTargetFilter();
    partial void OnIsNewRecipeChanged(bool value) => OnPropertyChanged(nameof(HasSelection));

    private void ApplyTargetFilter()
    {
        var term = TargetSearchText.Trim();
        RecipeTargets.Clear();
        foreach (var target in _allTargets.Where(t => term.Length == 0 || t.Label.Contains(term, StringComparison.OrdinalIgnoreCase)))
            RecipeTargets.Add(target);
    }

    [RelayCommand]
    public async Task OpenNewRecipeAsync()
    {
        if (!CanEditRecipes) return;
        IsIngredientsOpen = false;
        SelectedTarget = null;
        TargetSearchText = DirectCostText = "";
        NewRecipeError = null;
        IsNewRecipeOpen = true;
        await LoadTargetsAsync();
    }

    [RelayCommand]
    public void CloseNewRecipe() => IsNewRecipeOpen = false;

    private async Task LoadTargetsAsync()
    {
        var products = await _session.Api.GetAllProductsAsync();
        _allTargets.Clear();
        if (!products.Success || products.Value is null)
        {
            NewRecipeError = products.Error ?? "تعذر تحميل قائمة الأصناف.";
            ApplyTargetFilter();
            return;
        }
        foreach (var product in products.Value.Where(p => p.IsAvailable).OrderBy(p => p.CategoryId).ThenBy(p => p.SortOrder))
        {
            if (product.Variants.Count == 0)
            {
                if (product.RecipeId is null) _allTargets.Add(new RecipeTarget(product.Id, null, product.Name, product.BasePricePiastres));
                continue;
            }
            foreach (var size in product.Variants.Where(v => v.RecipeId is null))
                _allTargets.Add(new RecipeTarget(product.Id, size.Id, $"{product.Name} - {size.Name}", size.PricePiastres));
        }
        ApplyTargetFilter();
    }

    [RelayCommand]
    public void WriteIngredients()
    {
        if (!CanEditRecipes) return;
        if (SelectedTarget is not { } target) { NewRecipeError = "اختار الصنف الأول."; return; }

        SelectedRecipe = null;
        CancelEdit();
        _draftTarget = target;
        _draftRequestId = $"req-{Guid.NewGuid():N}";
        IsNewRecipe = true;
        IsNewRecipeOpen = false;
        DetailError = null;
        IsDetailLoading = false;
        _detailVersion++; // an answer still on its way for another dish must not replace the draft
        Detail = new RecipeCostDetailDto("", target.Label, true, target.ProductId, target.Label, null,
            target.PricePiastres, target.VariantId is null ? "product" : "variant", Array.Empty<RecipeCostLineDto>(),
            0, 0, 0, 0, Array.Empty<string>(), 0, 0, null, null, null);
        StartEdit();
        OnPropertyChanged(nameof(HasDetail));
    }

    [RelayCommand]
    public async Task SaveDirectCostAsync()
    {
        if (IsSavingDirectCost || !CanSetDirectCost) return;
        NewRecipeError = null;
        if (SelectedTarget is not { } target) { NewRecipeError = "اختار الصنف الأول."; return; }
        if (!CashInput.TryParse(DirectCostText, out var cost) || cost <= 0) { NewRecipeError = "اكتب تكلفة القطعة بالجنيه."; return; }

        IsSavingDirectCost = true;
        try
        {
            var actor = _session.CurrentUser!.Id;
            // Named after the dish or size, so saying it again changes the same piece instead of piling up copies.
            var key = $"direct-{target.VariantId ?? target.ProductId}";
            var item = await _session.Api.CreateInventoryItemAsync(new CreateInventoryItemRequest(
                key, $"تكلفة {target.Label}", "تكلفة مباشرة", "قطعة", 0, false, "Purchase", null, actor));
            if (!item.Success || item.Value is null) { NewRecipeError = item.Error ?? "تعذر حفظ التكلفة."; return; }

            var priced = await _session.Api.SetEstimatedCostAsync(new SetEstimatedCostRequest(item.Value.Id, cost, actor));
            if (!priced.Success) { NewRecipeError = priced.Error ?? "تعذر حفظ التكلفة."; return; }

            var saved = await _session.Api.SaveRecipeAsync(new SaveRecipeRequest(
                key, null, target.ProductId, target.Label, true,
                new[] { new RecipeLineInput(item.Value.Id, 1000, "Direct", null) }, actor, null, null, target.VariantId));
            if (!saved.Success) { NewRecipeError = saved.Error ?? "تعذر حفظ الوصفة."; return; }

            IsNewRecipeOpen = false;
            await ReloadIngredientsAsync();
            await RefreshAfterCostChangeAsync();
            SelectedRecipe = Recipes.FirstOrDefault(r => r.Cost.RecipeId == saved.Value?.Id) ?? SelectedRecipe;
        }
        finally { IsSavingDirectCost = false; }
    }
}
