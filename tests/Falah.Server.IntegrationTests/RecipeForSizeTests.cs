namespace Falah.Server.IntegrationTests;

using System.Net;
using System.Net.Http.Json;
using Falah.Application.Inventory;
using Falah.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>Owner, 2026-12-11: 52 of the 112 dishes are sold in sizes (or bread types), so a recipe and its cost belong to a
/// size. Saving a recipe for one size must not become the recipe of the whole dish, and its margin is on that size's price.</summary>
public class RecipeForSizeTests : IAsyncLifetime
{
    private FalahApiFactory _factory = default!;
    private HttpClient _client = default!;
    private string _ownerId = default!;
    private string _productId = default!;
    private string _smallId = default!;
    private string _largeId = default!;
    private string _riceId = default!;

    public async Task InitializeAsync()
    {
        _factory = new FalahApiFactory();
        _client = _factory.CreateAuthenticatedClient();
        _ownerId = await _factory.SeedUserAsync("المالك", "owner", "all");
        _productId = await _factory.SeedProductAsync(3500, "أرز");
        _smallId = $"var-{Guid.NewGuid():N}";
        _largeId = $"var-{Guid.NewGuid():N}";
        await _factory.QueryAsync(async db =>
        {
            db.ProductVariants.Add(new ProductVariantEntity { Id = _smallId, ProductId = _productId, Name = "صغير", PricePiastres = 3500 });
            db.ProductVariants.Add(new ProductVariantEntity { Id = _largeId, ProductId = _productId, Name = "كبير", PricePiastres = 5500 });
            await db.SaveChangesAsync();
            return 0;
        });
        var item = await _client.PostAsJsonAsync("/api/inventory/items",
            new CreateInventoryItemRequest($"req-{Guid.NewGuid():N}", "رز", "خامات", "كيلو", 0, false, "Purchase", null, _ownerId));
        item.EnsureSuccessStatusCode();
        _riceId = (await item.Content.ReadFromJsonAsync<CreateInventoryItemResult>())!.Id;
        (await _client.PutAsJsonAsync($"/api/inventory/items/{_riceId}/estimated-cost",
            new SetEstimatedCostRequest(_riceId, 4000, _ownerId))).EnsureSuccessStatusCode();
    }

    public Task DisposeAsync() { _factory.Dispose(); return Task.CompletedTask; }

    private async Task<HttpResponseMessage> SaveAsync(string? variantId, long riceMilliUnits, string? recipeId = null, bool active = true,
        string name = "أرز - كبير") =>
        await _client.PostAsJsonAsync("/api/recipes", new SaveRecipeRequest(
            $"req-{Guid.NewGuid():N}", recipeId, _productId, name, active,
            new[] { new RecipeLineInput(_riceId, riceMilliUnits, "Direct", null) }, _ownerId, null, null, variantId));

    private async Task<(string? Product, string? Small, string? Large)> LinksAsync() => await _factory.QueryAsync(async db => (
        (await db.Products.AsNoTracking().SingleAsync(p => p.Id == _productId)).RecipeId,
        (await db.ProductVariants.AsNoTracking().SingleAsync(v => v.Id == _smallId)).RecipeId,
        (await db.ProductVariants.AsNoTracking().SingleAsync(v => v.Id == _largeId)).RecipeId));

    [Fact]
    public async Task A_recipe_saved_for_a_size_belongs_to_that_size_only()
    {
        var response = await SaveAsync(_largeId, 400);
        response.EnsureSuccessStatusCode();
        var recipe = (await response.Content.ReadFromJsonAsync<RecipeDto>())!;

        Assert.Equal((null, null, recipe.Id), await LinksAsync());
    }

    [Fact]
    public async Task Its_cost_and_margin_are_on_that_sizes_price()
    {
        (await SaveAsync(_largeId, 400)).EnsureSuccessStatusCode();

        var rows = await _client.GetFromJsonAsync<List<RecipeCostSummaryDto>>($"/api/recipes/cost-summary?actorUserId={_ownerId}");

        var row = Assert.Single(rows!, r => r.ProductId == _productId);
        Assert.Equal(1600, row.KnownCostPiastres); // 0.400 kg x 40.00
        Assert.Equal(5500, row.SellingPricePiastres);
        Assert.Equal(3900, row.ContributionPiastres);
        var detail = await _client.GetFromJsonAsync<RecipeCostDetailDto>($"/api/recipes/{row.RecipeId}/cost-detail?actorUserId={_ownerId}");
        Assert.Equal(5500, detail!.SellingPricePiastres);
        Assert.Equal("variant", detail.PriceBasis);
    }

    [Fact]
    public async Task Editing_a_size_recipe_does_not_make_it_the_recipe_of_the_whole_dish()
    {
        var recipe = (await (await SaveAsync(_largeId, 400)).Content.ReadFromJsonAsync<RecipeDto>())!;

        // The recipes screen edits an existing recipe without naming a size.
        (await SaveAsync(null, 450, recipe.Id)).EnsureSuccessStatusCode();

        Assert.Equal((null, null, recipe.Id), await LinksAsync());
    }

    [Fact]
    public async Task Switching_a_size_recipe_off_unlinks_the_size()
    {
        var recipe = (await (await SaveAsync(_largeId, 400)).Content.ReadFromJsonAsync<RecipeDto>())!;

        (await SaveAsync(null, 400, recipe.Id, active: false)).EnsureSuccessStatusCode();

        Assert.Equal((null, null, null), await LinksAsync());
    }

    [Fact]
    public async Task A_size_of_another_dish_is_refused()
    {
        var before = await _factory.QueryAsync(db => db.Recipes.CountAsync()); // the test host seeds a demo recipe

        var response = await SaveAsync("var-of-nobody", 400);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(before, await _factory.QueryAsync(db => db.Recipes.CountAsync()));
    }

    [Fact]
    public async Task A_dish_with_every_size_costed_is_not_counted_as_having_no_recipe()
    {
        (await SaveAsync(_smallId, 200, name: "أرز - صغير")).EnsureSuccessStatusCode();
        var before = await _client.GetFromJsonAsync<RecipeCostCoverageDto>($"/api/recipes/cost-coverage?actorUserId={_ownerId}");
        (await SaveAsync(_largeId, 400)).EnsureSuccessStatusCode();
        var after = await _client.GetFromJsonAsync<RecipeCostCoverageDto>($"/api/recipes/cost-coverage?actorUserId={_ownerId}");

        // One size costed: the dish still counts as unfinished. Both costed: it leaves the count.
        Assert.Equal(before!.ProductsWithoutRecipeCount - 1, after!.ProductsWithoutRecipeCount);
    }
}
