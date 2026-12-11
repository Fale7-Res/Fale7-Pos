using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Falah.Application.Inventory;
using Falah.Application.Menu;
using Falah.Client.CashierWinUI.Services;
using Falah.Client.CashierWinUI.ViewModels;

namespace Falah.Client.Tests;

/// <summary>Owner, 2026-12-11: no screen could add an ingredient, give it a price, or start a recipe for a dish - so no dish
/// had a cost (112 dishes, none with a recipe). These are the three ways in, plus one number for a dish nobody breaks down.</summary>
public class RecipeAuthoringTests
{
    private sealed class Server : HttpMessageHandler
    {
        public readonly List<(string Method, string Path, JsonElement Body)> Writes = new();
        public readonly List<InventoryItemDto> Items = new();
        public readonly List<ProductDetailsDto> Products = new();
        public bool RefusePrice;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method != HttpMethod.Get)
            {
                var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.Clone();
                Writes.Add((request.Method.Method, path, body));
                if (path == "/api/inventory/items")
                {
                    var id = "inv-" + body.GetProperty("requestId").GetString();
                    var replay = Items.Any(i => i.Id == id);
                    if (!replay) Items.Add(Item(id, body.GetProperty("name").GetString()!, body.GetProperty("unit").GetString()!));
                    return Ok(new CreateInventoryItemResult(id, replay));
                }
                if (path.EndsWith("/estimated-cost"))
                {
                    if (RefusePrice) return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) { Content = JsonContent.Create(new { error = "السعر مرفوض" }) };
                    var id = Uri.UnescapeDataString(path.Split('/')[4]);
                    var index = Items.FindIndex(i => i.Id == id);
                    Items[index] = Items[index] with { EstimatedUnitCostPiastres = body.GetProperty("estimatedUnitCostPiastres").GetInt64() };
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }
                if (path == "/api/recipes")
                    return Ok(new RecipeDto("recipe-" + body.GetProperty("requestId").GetString(), body.GetProperty("productId").GetString()!,
                        body.GetProperty("name").GetString()!, true, Array.Empty<RecipeLineDto>()));
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (path == "/api/inventory/items") return Ok(Items);
            if (path == "/api/products/all") return Ok(Products);
            if (path == "/api/recipes/cost-summary") return Ok(Array.Empty<RecipeCostSummaryDto>());
            if (path == "/api/recipes/cost-coverage") return Ok(new RecipeCostCoverageDto(0, 0, 0, 0, 0, 0));
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = JsonContent.Create(new { error = "غير موجود" }) };
        }

        private static HttpResponseMessage Ok<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
        public static InventoryItemDto Item(string id, string name, string unit, long? price = null) =>
            new(id, name, "خامات", unit, 0, true, false, "Purchase", null, 0, false, price);
    }

    private static (RecipesViewModel Vm, Server Server) Setup()
    {
        var server = new Server();
        server.Products.Add(new ProductDetailsDto("rice", "c", "أرز", 3500, false, null, true, 1, null,
            new[] { new ProductVariantDetailsDto("small", "صغير", 3500, "recipe-old"), new ProductVariantDetailsDto("large", "كبير", 5500, null) }));
        server.Products.Add(new ProductDetailsDto("cola", "c", "كولا", 2000, false, null, true, 2, null, Array.Empty<ProductVariantDetailsDto>()));
        server.Products.Add(new ProductDetailsDto("done", "c", "فول", 1500, false, null, true, 3, "recipe-done", Array.Empty<ProductVariantDetailsDto>()));
        var session = new AppSession(new ApiClient(new HttpClient(server) { BaseAddress = new Uri("http://fixture.invalid") }))
        {
            CurrentUser = new("owner", "fixture", "owner", new[] { "all" }),
        };
        return (new RecipesViewModel(session), server);
    }

    [Fact]
    public async Task A_new_ingredient_is_created_and_then_given_its_price()
    {
        var (vm, server) = Setup();
        await vm.LoadAsync();
        await vm.OpenIngredientsCommand.ExecuteAsync(null);
        vm.IngredientName = "  لحمة ";
        vm.IngredientUnitIndex = 0;
        vm.IngredientPriceText = "٤٠٠";

        await vm.SaveIngredientCommand.ExecuteAsync(null);

        Assert.Null(vm.IngredientError);
        Assert.Equal(2, server.Writes.Count);
        Assert.Equal("لحمة", server.Writes[0].Body.GetProperty("name").GetString());
        Assert.Equal("كيلو", server.Writes[0].Body.GetProperty("unit").GetString());
        Assert.Equal(40000, server.Writes[1].Body.GetProperty("estimatedUnitCostPiastres").GetInt64());
        var row = Assert.Single(vm.IngredientRows);
        Assert.Equal("400.00 ج / كيلو", row.PriceDisplay);
        Assert.Equal("", vm.IngredientName); // ready for the next one
    }

    [Fact]
    public async Task A_price_that_failed_to_save_is_retried_on_the_same_ingredient()
    {
        var (vm, server) = Setup();
        await vm.OpenIngredientsCommand.ExecuteAsync(null);
        vm.IngredientName = "رز";
        vm.IngredientPriceText = "40";
        server.RefusePrice = true;
        await vm.SaveIngredientCommand.ExecuteAsync(null);
        Assert.Equal("السعر مرفوض", vm.IngredientError);

        server.RefusePrice = false;
        await vm.SaveIngredientCommand.ExecuteAsync(null);

        Assert.Single(server.Items);
        Assert.Equal(4000, server.Items[0].EstimatedUnitCostPiastres);
        Assert.Single(server.Writes, w => w.Path == "/api/inventory/items");
    }

    [Fact]
    public async Task Choosing_an_ingredient_changes_its_price_only()
    {
        var (vm, server) = Setup();
        server.Items.Add(Server.Item("inv-1", "رز", "كيلو", 4000));
        await vm.OpenIngredientsCommand.ExecuteAsync(null);
        vm.SelectedIngredient = Assert.Single(vm.IngredientRows);
        Assert.Equal("40.00", vm.IngredientPriceText);
        Assert.False(vm.CanNameIngredient);

        vm.IngredientPriceText = "45.50";
        await vm.SaveIngredientCommand.ExecuteAsync(null);

        var write = Assert.Single(server.Writes);
        Assert.Equal("/api/inventory/items/inv-1/estimated-cost", write.Path);
        Assert.Equal(4550, write.Body.GetProperty("estimatedUnitCostPiastres").GetInt64());
    }

    [Theory]
    [InlineData("", "40")]
    [InlineData("رز", "")]
    [InlineData("رز", "0")]
    [InlineData("لحمة", "40")] // already there
    public async Task Nothing_is_sent_for_a_missing_name_a_missing_price_or_a_name_already_used(string name, string price)
    {
        var (vm, server) = Setup();
        server.Items.Add(Server.Item("inv-1", "لحمة", "كيلو", 4000));
        await vm.OpenIngredientsCommand.ExecuteAsync(null);
        vm.IngredientName = name;
        vm.IngredientPriceText = price;

        await vm.SaveIngredientCommand.ExecuteAsync(null);

        Assert.NotNull(vm.IngredientError);
        Assert.Empty(server.Writes);
    }

    [Fact]
    public async Task The_new_recipe_list_offers_what_has_no_recipe_yet_size_by_size()
    {
        var (vm, _) = Setup();

        await vm.OpenNewRecipeCommand.ExecuteAsync(null);

        Assert.Equal(new[] { "أرز - كبير", "كولا" }, vm.RecipeTargets.Select(t => t.Label).ToArray());
        vm.TargetSearchText = "كولا";
        Assert.Equal("كولا", Assert.Single(vm.RecipeTargets).Label);
    }

    [Fact]
    public async Task A_direct_cost_becomes_one_priced_piece_on_that_size()
    {
        var (vm, server) = Setup();
        await vm.OpenNewRecipeCommand.ExecuteAsync(null);
        vm.SelectedTarget = vm.RecipeTargets.Single(t => t.VariantId == "large");
        vm.DirectCostText = "12.50";

        await vm.SaveDirectCostCommand.ExecuteAsync(null);

        Assert.Null(vm.NewRecipeError);
        Assert.Equal(new[] { "/api/inventory/items", "/api/inventory/items/inv-direct-large/estimated-cost", "/api/recipes" },
            server.Writes.Select(w => w.Path).ToArray());
        Assert.Equal(1250, server.Writes[1].Body.GetProperty("estimatedUnitCostPiastres").GetInt64());
        var recipe = server.Writes[2].Body;
        Assert.Equal("large", recipe.GetProperty("variantId").GetString());
        Assert.Equal("أرز - كبير", recipe.GetProperty("name").GetString());
        var line = Assert.Single(recipe.GetProperty("lines").EnumerateArray());
        Assert.Equal(1000, line.GetProperty("quantityMilliUnits").GetInt64());
        Assert.False(vm.IsNewRecipeOpen);
    }

    [Fact]
    public async Task Writing_the_ingredients_of_a_new_recipe_creates_it_for_the_chosen_dish()
    {
        var (vm, server) = Setup();
        server.Items.Add(Server.Item("inv-1", "لحمة", "كيلو", 40000));
        await vm.LoadAsync();
        await vm.OpenNewRecipeCommand.ExecuteAsync(null);
        vm.SelectedTarget = vm.RecipeTargets.Single(t => t.ProductId == "cola");

        vm.WriteIngredientsCommand.Execute(null);
        Assert.True(vm.IsEditing);
        Assert.True(vm.HasSelection);
        Assert.True(vm.HasDetail);
        vm.IngredientToAdd = Assert.Single(vm.Ingredients);
        vm.AddIngredientCommand.Execute(null);
        vm.EditorLines[0].QuantityText = "0.250";
        await vm.SaveCommand.ExecuteAsync(null);

        var recipe = Assert.Single(server.Writes).Body;
        Assert.Equal(JsonValueKind.Null, recipe.GetProperty("recipeId").ValueKind);
        Assert.Equal(JsonValueKind.Null, recipe.GetProperty("variantId").ValueKind);
        Assert.Equal("cola", recipe.GetProperty("productId").GetString());
        Assert.Equal("كولا", recipe.GetProperty("name").GetString());
        Assert.Equal(250, recipe.GetProperty("lines")[0].GetProperty("quantityMilliUnits").GetInt64());
        Assert.False(vm.IsEditing);
    }

    [Fact]
    public async Task Cancelling_a_new_recipe_leaves_nothing_behind()
    {
        var (vm, server) = Setup();
        await vm.OpenNewRecipeCommand.ExecuteAsync(null);
        vm.SelectedTarget = vm.RecipeTargets[0];
        vm.WriteIngredientsCommand.Execute(null);

        vm.CancelEditCommand.Execute(null);

        Assert.False(vm.IsEditing);
        Assert.False(vm.HasSelection);
        Assert.Empty(server.Writes);
    }

    [Fact]
    public void A_sizes_recipe_is_listed_under_the_size()
    {
        var row = new RecipesViewModel.RecipeRow
        {
            Cost = new RecipeCostSummaryDto("r", "أرز - كبير", true, "rice", "أرز", "c", 5500, 0, 0, 0, 0, 0, 0, Array.Empty<string>(), null, null, null),
        };
        Assert.Equal("أرز - كبير", row.Name);
    }
}
