namespace Falah.Infrastructure.Inventory;

using Falah.Application.Inventory;
using Falah.Domain.Common;
using Falah.Domain.Inventory;
using Falah.Domain.Orders;
using Falah.Infrastructure.Persistence;
using Falah.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>Read-only projections over Inventory/Recipe/Costing state. Every balance/cost figure is
/// derived at query time from the movement log and current recipe/purchase data - nothing is stored
/// as a separately-maintained running total that could drift (same principle as
/// TreasuryBalanceQuery for cash).</summary>
public sealed class InventoryQueryService
{
    private readonly FalahDbContext _db;
    public InventoryQueryService(FalahDbContext db) => _db = db;

    public async Task<List<InventoryItemDto>> ListInventoryItemsAsync(CancellationToken ct = default)
    {
        var items = await _db.InventoryItems.AsNoTracking().ToListAsync(ct);
        var balances = await _db.StockMovements.AsNoTracking()
            .GroupBy(m => m.InventoryItemId)
            .Select(g => new { Id = g.Key, Balance = g.Sum(m => m.Direction == nameof(StockDirection.In) ? m.QuantityMilliUnits : -m.QuantityMilliUnits) })
            .ToDictionaryAsync(g => g.Id, g => g.Balance, ct);

        return items.Select(i =>
        {
            var balance = balances.GetValueOrDefault(i.Id, 0);
            return new InventoryItemDto(i.Id, i.Name, i.Category, i.Unit, i.MinimumMilliUnits, i.Active,
                i.IsPackaging, i.CostSource, i.StandardDailyUsageMilliUnits, balance, balance <= i.MinimumMilliUnits,
                i.EstimatedUnitCostPiastres);
        }).ToList();
    }

    public async Task<long> GetStockBalanceAsync(string inventoryItemId, CancellationToken ct = default)
    {
        return await _db.StockMovements.AsNoTracking().Where(m => m.InventoryItemId == inventoryItemId)
            .SumAsync(m => (long?)(m.Direction == nameof(StockDirection.In) ? m.QuantityMilliUnits : -m.QuantityMilliUnits), ct) ?? 0;
    }

    public async Task<List<StockMovementDto>> ListStockMovementsAsync(string? inventoryItemId, int limit = 50, CancellationToken ct = default,
        DateTimeOffset? from = null, DateTimeOffset? to = null, bool lossesOnly = false)
    {
        if (from > to) (from, to) = (to, from);
        var query = _db.StockMovements.AsNoTracking().AsQueryable();
        if (inventoryItemId is not null) query = query.Where(m => m.InventoryItemId == inventoryItemId);
        if (from is not null) query = query.Where(m => m.CreatedAtUtc >= from);
        if (to is not null) query = query.Where(m => m.CreatedAtUtc <= to);
        if (lossesOnly) query = query.Where(m => m.Type == "Waste" || m.Type == "Spoilage" || m.Type == "Breakage");
        var rows = await query.OrderByDescending(m => m.CreatedAtUtc).ThenByDescending(m => m.Id).Take(Math.Clamp(limit, 1, 500)).ToListAsync(ct);
        return rows.Select(m => new StockMovementDto(m.InventoryItemId, m.Type, m.Direction, m.QuantityMilliUnits,
            m.UnitCostPiastres, m.LossValuePiastres, m.ReferenceType, m.ReferenceId, m.Reason, m.CreatedBy, m.ApprovedBy, m.CreatedAtUtc)).ToList();
    }

    public async Task<LossSummaryDto> GetLossSummaryAsync(DateOnly businessDate, CancellationToken ct = default)
    {
        // Was: businessDate.ToDateTime(TimeOnly.MinValue), which treats Cairo local midnight as if
        // it were UTC midnight - misaligning this screen's day boundary by 2-3 hours against every
        // other business-day-scoped report in the system (they all go through BusinessClock).
        var (dayStart, dayEnd) = BusinessClock.UtcRangeForBusinessDate(businessDate);
        var lossTypes = new[] { nameof(StockMovementType.Waste), nameof(StockMovementType.Spoilage), nameof(StockMovementType.Breakage) };
        var rows = await _db.StockMovements.AsNoTracking()
            .Where(m => lossTypes.Contains(m.Type) && m.CreatedAtUtc >= dayStart && m.CreatedAtUtc < dayEnd)
            .Select(m => new { m.Type, m.LossValuePiastres }).ToListAsync(ct);

        var byType = rows.GroupBy(m => m.Type).ToDictionary(g => g.Key, g => g.Sum(m => m.LossValuePiastres ?? 0));
        return new LossSummaryDto(rows.Sum(m => m.LossValuePiastres ?? 0), rows.Count, byType)
        {
            UnknownValueMovementCount = rows.Count(m => m.LossValuePiastres is null),
            UnknownValueByType = rows.Where(m => m.LossValuePiastres is null).GroupBy(m => m.Type).ToDictionary(g => g.Key, g => g.Count())
        };
    }

    public async Task<IngredientCostDto> GetIngredientCostAsync(string inventoryItemId, CancellationToken ct = default)
    {
        var ctx = await LoadCostingContextAsync(ct);
        var item = ctx.InventoryItems.FirstOrDefault(i => i.Id == inventoryItemId);
        var result = CostingRules.IngredientUnitCost(item, ctx);
        return new IngredientCostDto(inventoryItemId, result.UnitCost?.Piastres, result.Source.ToString());
    }

    public async Task<RecipeCostDto> GetRecipeCostAsync(string recipeId, CancellationToken ct = default)
    {
        var recipeEntity = await _db.Recipes.AsNoTracking().Include(r => r.Items).FirstOrDefaultAsync(r => r.Id == recipeId, ct)
            ?? throw new InvalidOperationException("الوصفة غير موجودة.");
        var lines = recipeEntity.Items.Select(ToDomainLine).ToList();
        var ctx = await LoadCostingContextAsync(ct);
        var result = CostingRules.ComputeRecipeCost(lines, ctx);
        return new RecipeCostDto(result.KnownCost.Piastres, result.FoodCost.Piastres, result.PackagingCost.Piastres,
            result.CompletenessPercent, result.Missing, result.LineCount, result.KnownLineCount);
    }

    public async Task<PrepRecipeCostDto> GetPrepRecipeCostAsync(string prepRecipeId, CancellationToken ct = default)
    {
        var prepEntity = await _db.PrepRecipes.AsNoTracking().Include(p => p.Lines).FirstOrDefaultAsync(p => p.Id == prepRecipeId, ct)
            ?? throw new InvalidOperationException("الخلطة غير موجودة.");
        var prep = new PrepRecipe(prepEntity.Id, prepEntity.OutputInventoryItemId, prepEntity.OutputQuantityMilliUnits, prepEntity.Active);
        var lines = prepEntity.Lines.Select(l => new PrepRecipeLine(l.PrepRecipeId, l.InventoryItemId, l.QuantityMilliUnits)).ToList();
        var ctx = await LoadCostingContextAsync(ct);
        var result = CostingRules.ComputePrepRecipeCost(prep, lines, ctx);
        return new PrepRecipeCostDto(result.UnitCost?.Piastres, result.KnownCost.Piastres, result.Completeness, result.Missing, result.LineCount, result.KnownLineCount);
    }

    /// <param name="sellingPricePiastres">Null asks the system to resolve the price itself from the
    /// product this recipe belongs to. It used to be required, which meant "is this item profitable"
    /// could only be answered by a caller that already knew the price - and any caller that passed a
    /// stale or wrong one got a confident answer about a price the restaurant does not charge.</param>
    public async Task<MenuItemProfitabilityDto> GetMenuItemProfitabilityAsync(string recipeId, long? sellingPricePiastres, CancellationToken ct = default)
    {
        sellingPricePiastres ??= await ResolveSellingPriceAsync(recipeId, ct);
        var recipeCost = await GetRecipeCostAsync(recipeId, ct);
        // A recipe that is empty, or only partly priced, has no margin to report - it used to
        // report a zero food cost and a hundred percent contribution, which is the most flattering
        // possible answer and never a true one.
        var complete = recipeCost.LineCount > 0 && recipeCost.KnownLineCount == recipeCost.LineCount;
        var result = CostingRules.MenuItemProfitability(
            Money.FromPiastres(sellingPricePiastres.Value), Money.FromPiastres(recipeCost.KnownCostPiastres), complete);
        return new MenuItemProfitabilityDto(result.FoodCostPercent, result.Contribution?.Piastres, result.ContributionPercent,
            recipeCost.CompletenessPercent, recipeCost.Missing);
    }

    /// <summary>The price the restaurant actually charges for the product this recipe makes. A
    /// product priced only through its variants has no single price, so the cheapest is used - the
    /// same "من ..." figure the menu card itself shows. Zero when nothing links back to a product,
    /// which CostingRules already treats as an unanswerable margin rather than a free item.</summary>
    private async Task<long> ResolveSellingPriceAsync(string recipeId, CancellationToken ct)
    {
        var direct = await _db.Products.AsNoTracking()
            .Where(p => p.RecipeId == recipeId)
            .Select(p => (long?)p.BasePricePiastres).FirstOrDefaultAsync(ct);
        if (direct is { } basePrice and > 0) return basePrice;

        var variantPrice = await _db.ProductVariants.AsNoTracking()
            .Where(v => v.RecipeId == recipeId && v.PricePiastres > 0)
            .OrderBy(v => v.PricePiastres)
            .Select(v => (long?)v.PricePiastres).FirstOrDefaultAsync(ct);
        return variantPrice ?? 0;
    }

    /// <summary>Theoretical usage (sales x CURRENT recipe - recipes are not versioned per sale, a
    /// known, stated limitation, not a silent inaccuracy) vs what was actually logged as usage/
    /// waste for one ingredient. A physical count's own net adjustment is surfaced alongside,
    /// never merged into the variance figure - see InventoryRules.UnexplainedVariance.</summary>
    public async Task<VarianceDto> GetVarianceAsync(string inventoryItemId, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct = default)
    {
        var recipeLineRows = await _db.RecipeItems.AsNoTracking()
            .Where(ri => ri.InventoryItemId == inventoryItemId)
            .Join(_db.Recipes.AsNoTracking().Where(r => r.Active), ri => ri.RecipeId, r => r.Id, (ri, r) => new { ri.QuantityMilliUnits, ri.Kind, ri.YieldUnitsPerBaseUnit, RecipeId = r.Id })
            .ToListAsync(ct);

        long theoretical = 0;
        if (recipeLineRows.Count > 0)
        {
            var orderItemRows = await _db.OrderItems.AsNoTracking()
                .Join(_db.Orders.AsNoTracking().Where(o => o.Status != Falah.Infrastructure.Orders.OrderEnumMapping.CancelledWire
                        && (from == null || o.CreatedAtUtc >= from) && (to == null || o.CreatedAtUtc <= to)),
                    oi => oi.OrderId, o => o.Id, (oi, _) => new { oi.ProductId, oi.VariantId, oi.Quantity })
                .ToListAsync(ct);

            var productRecipeIds = await _db.Products.AsNoTracking().ToDictionaryAsync(p => p.Id, p => p.RecipeId, ct);
            var variantRecipeIds = await _db.ProductVariants.AsNoTracking().ToDictionaryAsync(v => v.Id, v => v.RecipeId, ct);

            // Effective recipe per sold line: variant's own recipe override, falling back to the
            // product's recipe when the variant has none - exactly `variant?.recipeId ||
            // product?.recipeId` from the reference app's theoreticalIngredientUsage.
            var soldQuantityByRecipe = orderItemRows
                .Select(x => new
                {
                    RecipeId = (x.VariantId is not null && variantRecipeIds.TryGetValue(x.VariantId, out var variantRecipeId) && variantRecipeId is not null)
                        ? variantRecipeId
                        : productRecipeIds.GetValueOrDefault(x.ProductId),
                    x.Quantity,
                })
                .Where(x => x.RecipeId is not null)
                .GroupBy(x => x.RecipeId)
                .ToDictionary(g => g.Key!, g => g.Sum(x => x.Quantity));

            foreach (var line in recipeLineRows)
            {
                var domainLine = new RecipeLine(inventoryItemId, line.QuantityMilliUnits, Enum.Parse<RecipeLineKind>(line.Kind), line.YieldUnitsPerBaseUnit);
                var baseQty = CostingRules.BaseQuantityMilliUnits(domainLine);
                if (baseQty is null) continue;

                theoretical += baseQty.Value * soldQuantityByRecipe.GetValueOrDefault(line.RecipeId, 0);
            }
        }

        var facts = await LoadFactsAsync(inventoryItemId, ct);
        var actual = InventoryRules.ActualMovementTotals(facts, inventoryItemId, from, to);
        var result = InventoryRules.UnexplainedVariance(theoretical, actual);
        return new VarianceDto(result.TheoreticalUsageMilliUnits, result.RecordedConsumptionMilliUnits, result.VarianceMilliUnits, result.CountAdjustmentNetMilliUnits);
    }

    /// <summary>Ported from sharedConsumptionReport in lib/costing-domain.mjs - standard vs actual
    /// daily usage for a shared/communal item (no per-order recipe line) over an explicit date
    /// range, days computed from that range exactly like the reference app's own CostingScreen.tsx
    /// caller does.</summary>
    public async Task<SharedConsumptionDto> GetSharedConsumptionReportAsync(string inventoryItemId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        var item = await _db.InventoryItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == inventoryItemId, ct)
            ?? throw new InvalidOperationException("الخامة غير موجودة.");
        var facts = await LoadFactsAsync(inventoryItemId, ct);
        var actual = InventoryRules.ActualMovementTotals(facts, inventoryItemId, from, to);
        var days = Math.Max(0, (int)Math.Round((to - from).TotalDays));
        var result = InventoryRules.SharedConsumptionReport(item.StandardDailyUsageMilliUnits, actual, days);
        return new SharedConsumptionDto(result.ActualDailyAvgMilliUnits, result.StandardDailyUsageMilliUnits, result.VarianceMilliUnitsPerDay, result.ConsumedMilliUnits);
    }

    public Task<List<RecipeDto>> ListRecipesAsync(CancellationToken ct = default) =>
        _db.Recipes.AsNoTracking().Include(r => r.Items).Select(r => ToRecipeDto(r)).ToListAsync(ct);

    public async Task<RecipeDto> GetRecipeAsync(string recipeId, CancellationToken ct = default) =>
        ToRecipeDto(await _db.Recipes.AsNoTracking().Include(r => r.Items).FirstOrDefaultAsync(r => r.Id == recipeId, ct)
            ?? throw new InvalidOperationException("الوصفة غير موجودة."));

    public Task<List<PrepRecipeDto>> ListPrepRecipesAsync(CancellationToken ct = default) =>
        _db.PrepRecipes.AsNoTracking().Include(p => p.Lines).Select(p => ToPrepRecipeDto(p)).ToListAsync(ct);

    public Task<List<OrderPackagingRuleDto>> ListOrderPackagingRulesAsync(CancellationToken ct = default) =>
        _db.OrderPackagingRules.AsNoTracking()
            .Select(r => new OrderPackagingRuleDto(r.Id, r.OrderType, r.InventoryItemId, r.QuantityMilliUnits, r.Active)).ToListAsync(ct);

    private async Task<List<StockMovementFacts>> LoadFactsAsync(string inventoryItemId, CancellationToken ct)
    {
        var rows = await _db.StockMovements.AsNoTracking().Where(m => m.InventoryItemId == inventoryItemId).ToListAsync(ct);
        return rows.Select(m => new StockMovementFacts(m.InventoryItemId, Enum.Parse<StockMovementType>(m.Type),
            m.UnitCostPiastres is { } c ? Money.FromPiastres(c) : null, m.CreatedAtUtc, m.QuantityMilliUnits,
            Enum.Parse<StockDirection>(m.Direction))).ToList();
    }

    /// <summary>Only PurchaseReceipt movements are loaded here - the sole movement type
    /// PurchasingRules.LastPurchaseUnitCost (and therefore every costing function) ever looks at.</summary>
    // -----------------------------------------------------------------------------------------
    // Costing read models - see CostingDtos.cs for why these exist.
    // -----------------------------------------------------------------------------------------

    /// <summary>One recipe, fully priced, line by line.</summary>
    public async Task<RecipeCostDetailDto> GetRecipeCostDetailAsync(string recipeId, CancellationToken ct = default)
    {
        var recipe = await _db.Recipes.AsNoTracking().Include(r => r.Items).FirstOrDefaultAsync(r => r.Id == recipeId, ct)
            ?? throw new InvalidOperationException("الوصفة غير موجودة.");

        var ctx = await LoadCostingContextAsync(ct);
        var units = await LoadItemUnitsAsync(ct);
        var (price, basis) = await ResolvePriceWithBasisAsync(recipeId, ct);
        var product = await _db.Products.AsNoTracking()
            .Where(p => p.Id == recipe.ProductId)
            .Select(p => new { p.Name, CategoryName = _db.Categories.Where(c => c.Id == p.CategoryId).Select(c => c.Name).FirstOrDefault() })
            .FirstOrDefaultAsync(ct);

        var domainLines = recipe.Items.Select(ToDomainLine).ToList();
        var cost = CostingRules.ComputeRecipeCost(domainLines, ctx);
        var profit = Profitability(price, cost);
        var lines = recipe.Items.Select(item => BuildCostLine(item, ctx, units)).ToList();

        return new RecipeCostDetailDto(
            recipe.Id, recipe.Name, recipe.Active, recipe.ProductId, product?.Name ?? recipe.ProductId, product?.CategoryName,
            price, basis, lines,
            cost.KnownCost.Piastres, cost.FoodCost.Piastres, cost.PackagingCost.Piastres,
            cost.CompletenessPercent, cost.Missing, cost.LineCount, cost.KnownLineCount,
            profit.FoodCostPercent, profit.Contribution?.Piastres, profit.ContributionPercent);
    }

    /// <summary>Every recipe's cost and margin in one read, so the list screen does not ask twice
    /// per row and then leave the owner to compare rows in their head.</summary>
    public async Task<List<RecipeCostSummaryDto>> ListRecipeCostSummariesAsync(CancellationToken ct = default)
    {
        var recipes = await _db.Recipes.AsNoTracking().Include(r => r.Items).ToListAsync(ct);
        var ctx = await LoadCostingContextAsync(ct);
        var products = await _db.Products.AsNoTracking()
            .Select(p => new { p.Id, p.Name, p.BasePricePiastres, p.CategoryId, p.RecipeId })
            .ToListAsync(ct);
        var categories = await _db.Categories.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.Name, ct);
        var variantPrices = await _db.ProductVariants.AsNoTracking()
            .Where(v => v.PricePiastres > 0 && v.RecipeId != null)
            .GroupBy(v => v.RecipeId!)
            .Select(g => new { RecipeId = g.Key, Price = g.Min(v => v.PricePiastres) })
            .ToDictionaryAsync(x => x.RecipeId, x => x.Price, ct);

        var byProduct = products.ToDictionary(p => p.Id);
        var result = new List<RecipeCostSummaryDto>(recipes.Count);
        foreach (var recipe in recipes)
        {
            var cost = CostingRules.ComputeRecipeCost(recipe.Items.Select(ToDomainLine).ToList(), ctx);
            byProduct.TryGetValue(recipe.ProductId, out var product);

            // A size's recipe is measured against that size's price, not the dish's base price.
            long? sizePrice = variantPrices.TryGetValue(recipe.Id, out var variantPrice) ? variantPrice : null;
            long? price = sizePrice is not null && product?.RecipeId != recipe.Id ? sizePrice
                : product is { BasePricePiastres: > 0 } ? product.BasePricePiastres
                : sizePrice;
            var profit = Profitability(price, cost);

            result.Add(new RecipeCostSummaryDto(
                recipe.Id, recipe.Name, recipe.Active, recipe.ProductId, product?.Name ?? recipe.ProductId,
                product is null ? null : categories.GetValueOrDefault(product.CategoryId),
                price, cost.KnownCost.Piastres, cost.FoodCost.Piastres, cost.PackagingCost.Piastres,
                cost.CompletenessPercent, cost.LineCount, cost.KnownLineCount, cost.Missing,
                profit.FoodCostPercent, profit.Contribution?.Piastres, profit.ContributionPercent));
        }
        return result;
    }

    /// <summary>How much of the menu can be trusted for profitability at all - the sentence that
    /// belongs above the list, before any individual row means anything.</summary>
    public async Task<RecipeCostCoverageDto> GetRecipeCostCoverageAsync(CancellationToken ct = default)
    {
        var summaries = await ListRecipeCostSummariesAsync(ct);
        var live = summaries.Where(s => s.Active).ToList();

        var productsWithoutRecipe = await _db.Products.AsNoTracking()
            // A dish sold in sizes is covered when every size on sale has its own recipe.
            .CountAsync(p => p.IsAvailable && p.RecipeId == null
                && (!p.Variants.Any(v => v.Active) || p.Variants.Any(v => v.Active && v.RecipeId == null)), ct);

        var ctx = await LoadCostingContextAsync(ct);
        var uncostedIngredients = ctx.InventoryItems
            .Count(i => CostingRules.IngredientUnitCost(i, ctx).UnitCost is null);

        return new RecipeCostCoverageDto(
            live.Count,
            live.Count(s => s.LineCount > 0 && s.KnownLineCount == s.LineCount),
            live.Count(s => s.KnownLineCount > 0 && s.KnownLineCount < s.LineCount),
            live.Count(s => s.LineCount == 0 || s.KnownLineCount == 0),
            productsWithoutRecipe,
            uncostedIngredients);
    }

    private static RecipeCostLineDto BuildCostLine(RecipeItemEntity entity, CostingContext ctx, IReadOnlyDictionary<string, string> units)
    {
        var line = ToDomainLine(entity);
        var item = ctx.InventoryItems.FirstOrDefault(i => i.Id == entity.InventoryItemId);
        var baseQuantity = CostingRules.BaseQuantityMilliUnits(line);
        var (unitCost, source) = CostingRules.IngredientUnitCost(item, ctx);

        // Three different reasons a line has no cost, needing three different actions: fix the
        // recipe's own conversion ratio, fix a circular batch, or go and enter a purchase invoice.
        string? missingReason = null;
        var sourceLabel = source.ToString();
        if (baseQuantity is null)
            missingReason = "سطر بالقطعة بدون معامل تحويل للوحدة";
        else if (unitCost is null)
        {
            if (CostingRules.IsCircularPrep(item, ctx))
            {
                sourceLabel = "Circular";
                missingReason = "خلطة تجهيز دائرية";
            }
            else if (item is null)
                missingReason = "الصنف غير موجود في المخزون";
            else
                missingReason = item.CostSource == CostSource.Prep
                    ? "خلطة التجهيز نفسها غير مكتملة التكلفة"
                    : "لا توجد فاتورة شراء ولا تكلفة تقديرية";
        }

        long? extended = baseQuantity is { } qty && unitCost is { } cost
            ? PurchasingRules.PurchaseLineTotal(qty, cost).Piastres
            : null;

        return new RecipeCostLineDto(
            entity.InventoryItemId, item?.Name ?? entity.InventoryItemId, units.GetValueOrDefault(entity.InventoryItemId, ""),
            entity.QuantityMilliUnits, entity.Kind, entity.YieldUnitsPerBaseUnit, baseQuantity,
            unitCost?.Piastres, sourceLabel,
            source == CostResultSource.Purchase ? PurchasingRules.LastPurchaseAt(ctx.StockMovements, entity.InventoryItemId) : null,
            extended, missingReason);
    }

    private static CostingRules.ProfitabilityResult Profitability(long? price, CostingRules.RecipeCostResult cost) =>
        price is { } p && p > 0
            ? CostingRules.MenuItemProfitability(Money.FromPiastres(p), cost.KnownCost, cost.IsComplete)
            : new CostingRules.ProfitabilityResult(null, null, null);

    private async Task<Dictionary<string, string>> LoadItemUnitsAsync(CancellationToken ct) =>
        await _db.InventoryItems.AsNoTracking().ToDictionaryAsync(i => i.Id, i => i.Unit, ct);

    /// <summary>The price AND where it came from. A "from 45" figure off the cheapest variant is a
    /// different statement from a single product price, and a margin computed on it means something
    /// different - so the screen showing it gets told which one it has.</summary>
    private async Task<(long? Price, string Basis)> ResolvePriceWithBasisAsync(string recipeId, CancellationToken ct)
    {
        var direct = await _db.Products.AsNoTracking()
            .Where(p => p.RecipeId == recipeId)
            .Select(p => (long?)p.BasePricePiastres).FirstOrDefaultAsync(ct);
        if (direct is { } basePrice and > 0) return (basePrice, "product");

        var variantPrice = await _db.ProductVariants.AsNoTracking()
            .Where(v => v.RecipeId == recipeId && v.PricePiastres > 0)
            .OrderBy(v => v.PricePiastres)
            .Select(v => (long?)v.PricePiastres).FirstOrDefaultAsync(ct);
        return variantPrice is { } price ? (price, "variant") : (null, "none");
    }

    // ===========================================================================================
    // Inventory read models - see InventoryOverviewDtos.cs for why these exist.
    // ===========================================================================================

    /// <summary>The whole storeroom: balance, value, and when each item last moved.</summary>
    public async Task<InventoryOverviewDto> GetInventoryOverviewAsync(CancellationToken ct = default)
    {
        var items = await _db.InventoryItems.AsNoTracking().ToListAsync(ct);
        var movements = await _db.StockMovements.AsNoTracking()
            .Select(m => new { m.InventoryItemId, m.Direction, m.QuantityMilliUnits, m.Type, m.CreatedAtUtc })
            .ToListAsync(ct);

        var byItem = movements.GroupBy(m => m.InventoryItemId).ToDictionary(g => g.Key, g => g.ToList());
        var ctx = await LoadCostingContextAsync(ct);

        var rows = new List<InventoryOverviewRowDto>(items.Count);
        foreach (var item in items)
        {
            var itemMovements = byItem.GetValueOrDefault(item.Id) ?? new();
            var balance = itemMovements.Sum(m => m.Direction == nameof(StockDirection.In) ? m.QuantityMilliUnits : -m.QuantityMilliUnits);
            var last = itemMovements.OrderByDescending(m => m.CreatedAtUtc).FirstOrDefault();

            var (unitCost, source) = CostingRules.IngredientUnitCost(
                ctx.InventoryItems.FirstOrDefault(i => i.Id == item.Id), ctx);

            // Value follows cost: an item nobody has priced has an UNKNOWN value, and adding a zero
            // for it into the storeroom total would understate the total while looking precise.
            long? value = unitCost is { } cost ? PurchasingRules.PurchaseLineTotal(balance, cost).Piastres : null;

            rows.Add(new InventoryOverviewRowDto(
                item.Id, item.Name, item.Category, item.Unit, item.IsPackaging, item.Active,
                balance, item.MinimumMilliUnits, balance <= item.MinimumMilliUnits,
                unitCost?.Piastres, source.ToString(), value,
                last?.CreatedAtUtc, last?.Type));
        }

        rows = rows.OrderBy(r => r.Category).ThenBy(r => r.Name).ToList();
        var live = rows.Where(r => r.Active).ToList();

        return new InventoryOverviewDto(
            rows,
            live.Sum(r => r.StockValuePiastres ?? 0),
            live.Count,
            live.Count(r => r.IsLowStock),
            live.Count(r => r.UnitCostPiastres is null),
            live.Count(r => r.UnitCostPiastres is null && r.BalanceMilliUnits > 0),
            live.Count(r => r.BalanceMilliUnits < 0));
    }

    /// <summary>One item in full - the drill-down behind a row above.</summary>
    public async Task<InventoryItemDetailDto> GetInventoryItemDetailAsync(
        string inventoryItemId, DateTimeOffset? from, DateTimeOffset? to, int movementLimit = 60, CancellationToken ct = default)
    {
        if (from > to) (from, to) = (to, from);
        var item = await _db.InventoryItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == inventoryItemId, ct)
            ?? throw new InvalidOperationException("الخامة غير موجودة.");

        var ctx = await LoadCostingContextAsync(ct);
        var domainItem = ctx.InventoryItems.FirstOrDefault(i => i.Id == inventoryItemId);
        var (unitCost, source) = CostingRules.IngredientUnitCost(domainItem, ctx);

        var facts = await LoadFactsAsync(inventoryItemId, ct);
        var balance = InventoryRules.StockBalanceMilliUnits(facts, inventoryItemId);
        var totals = InventoryRules.ActualMovementTotals(facts, inventoryItemId, from, to);
        var variance = await GetVarianceAsync(inventoryItemId, from, to, ct);

        var movements = await ListStockMovementRowsAsync(inventoryItemId, movementLimit, ct, from, to);

        return new InventoryItemDetailDto(
            item.Id, item.Name, item.Category, item.Unit, item.IsPackaging, item.Active,
            balance, item.MinimumMilliUnits, balance <= item.MinimumMilliUnits,
            unitCost?.Piastres, source.ToString(),
            source == CostResultSource.Purchase ? PurchasingRules.LastPurchaseAt(ctx.StockMovements, inventoryItemId) : null,
            unitCost is { } cost ? PurchasingRules.PurchaseLineTotal(balance, cost).Piastres : null,
            item.EstimatedUnitCostPiastres,
            new MovementTotalsDto(totals.PurchasedMilliUnits, totals.UsageMilliUnits, totals.WasteMilliUnits, totals.CountAdjustmentNetMilliUnits),
            variance,
            movements);
    }

    /// <summary>Movements carrying the name and unit of what moved, so a history is readable
    /// without a lookup per row.</summary>
    public async Task<List<StockMovementRowDto>> ListStockMovementRowsAsync(string? inventoryItemId, int limit = 60, CancellationToken ct = default, DateTimeOffset? from = null, DateTimeOffset? to = null)
    {
        if (from > to) (from, to) = (to, from);
        var query = _db.StockMovements.AsNoTracking().AsQueryable();
        if (inventoryItemId is not null) query = query.Where(m => m.InventoryItemId == inventoryItemId);
        if (from is not null) query = query.Where(m => m.CreatedAtUtc >= from);
        if (to is not null) query = query.Where(m => m.CreatedAtUtc <= to);
        var rows = await query.OrderByDescending(m => m.CreatedAtUtc).ThenByDescending(m => m.Id).Take(Math.Clamp(limit, 1, 500)).ToListAsync(ct);

        var itemIds = rows.Select(m => m.InventoryItemId).Distinct().ToList();
        var names = await _db.InventoryItems.AsNoTracking().Where(i => itemIds.Contains(i.Id))
            .Select(i => new { i.Id, i.Name, i.Unit }).ToDictionaryAsync(i => i.Id, i => i, ct);

        return rows.Select(m =>
        {
            names.TryGetValue(m.InventoryItemId, out var named);
            return new StockMovementRowDto(
                m.InventoryItemId, named?.Name ?? m.InventoryItemId, named?.Unit ?? "",
                m.Type, m.Direction, m.QuantityMilliUnits, m.UnitCostPiastres, m.LossValuePiastres,
                m.ReferenceType, m.ReferenceId, m.Reason, m.CreatedBy, m.ApprovedBy, m.CreatedAtUtc);
        }).ToList();
    }

    private async Task<CostingContext> LoadCostingContextAsync(CancellationToken ct)
    {
        var items = await _db.InventoryItems.AsNoTracking()
            .Select(i => new InventoryItem(i.Id, i.Name, Enum.Parse<CostSource>(i.CostSource), i.EstimatedUnitCostPiastres)).ToListAsync(ct);
        var prepEntities = await _db.PrepRecipes.AsNoTracking().ToListAsync(ct);
        var preps = prepEntities.Select(p => new PrepRecipe(p.Id, p.OutputInventoryItemId, p.OutputQuantityMilliUnits, p.Active)).ToList();
        var prepLineEntities = await _db.PrepRecipeLines.AsNoTracking().ToListAsync(ct);
        var prepLines = prepLineEntities.Select(l => new PrepRecipeLine(l.PrepRecipeId, l.InventoryItemId, l.QuantityMilliUnits)).ToList();
        var purchaseMovements = await _db.StockMovements.AsNoTracking()
            .Where(m => m.Type == nameof(StockMovementType.PurchaseReceipt) && m.UnitCostPiastres != null)
            .Select(m => new { m.InventoryItemId, m.UnitCostPiastres, m.CreatedAtUtc }).ToListAsync(ct);
        var movements = purchaseMovements.Select(m =>
            new StockMovementFacts(m.InventoryItemId, StockMovementType.PurchaseReceipt, Money.FromPiastres(m.UnitCostPiastres!.Value), m.CreatedAtUtc)).ToList();

        return new CostingContext(items, preps, prepLines, movements);
    }

    private static RecipeLine ToDomainLine(RecipeItemEntity e) =>
        new(e.InventoryItemId, e.QuantityMilliUnits, Enum.Parse<RecipeLineKind>(e.Kind), e.YieldUnitsPerBaseUnit);

    private static RecipeDto ToRecipeDto(RecipeEntity r) => new(r.Id, r.ProductId, r.Name, r.Active,
        r.Items.Select(i => new RecipeLineDto(i.InventoryItemId, i.QuantityMilliUnits, i.Kind, i.YieldUnitsPerBaseUnit)).ToList());

    private static PrepRecipeDto ToPrepRecipeDto(PrepRecipeEntity p) => new(p.Id, p.Name, p.OutputInventoryItemId, p.OutputQuantityMilliUnits, p.Active,
        p.Lines.Select(l => new PrepRecipeLineDto(l.InventoryItemId, l.QuantityMilliUnits)).ToList());
}
