using McpServerSugary.Refusals;
using McpServerSugary.Store;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace McpServerSugary.App;

public record RecipeDto(
    Guid Id,
    string Name,
    double? CookedGrams,
    double? Servings,
    IReadOnlyList<RecipeIngredient> Ingredients,
    int Uses,
    DateTimeOffset? LastUsedAt);

// Loaded is what the sheet opened with, on a change (StaleEdits).
public record SaveRecipeRequest(
    string? Name,
    double? CookedGrams,
    double? Servings,
    IReadOnlyList<RecipeIngredient>? Ingredients,
    SaveRecipeRequest? Loaded = null);

// The household's recipes, kept as their shape alone: which of its foods, how much of each, and
// what the pot makes. The app works out the carbs from the foods as they are now.
public static class RecipeEndpoints
{
    private const int MaxName = 200;
    private const double MaxAmount = 5000;
    private const double MaxCookedGrams = 50000;
    private const double MaxServings = 100;
    private const int MaxIngredients = 60;

    public static void MapRecipeEndpoints(this IEndpointRouteBuilder api)
    {
        var recipes = api.MapGroup("/recipes");
        recipes.MapGet("/", ListAsync);
        recipes.MapPost("/", CreateAsync);
        recipes.MapPut("/{id:guid}", UpdateAsync);
        recipes.MapDelete("/{id:guid}", DeleteAsync);
    }

    // Most recently eaten first by the person asking, as the foods are, so the two sit in one list.
    private static async Task<IReadOnlyList<RecipeDto>> ListAsync(SugaryDbContext db, CancellationToken ct)
    {
        var recipes = await db.Recipes.AsNoTracking().ToListAsync(ct);
        var uses = await UsesAsync(db, null, ct);
        return [.. recipes
            .Select(recipe => ToDto(recipe, uses))
            .OrderByDescending(recipe => recipe.LastUsedAt ?? DateTimeOffset.MinValue)
            .ThenBy(recipe => recipe.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    private static async Task<IResult> CreateAsync(
        SaveRecipeRequest request, SugaryDbContext db, TimeProvider clock, HttpContext http, CancellationToken ct,
        Guid? id = null)
    {
        if (id is { } named && await db.Recipes.IsKeptAsync(named, ct))
        {
            return await UpdateAsync(named, request with { Loaded = null }, db, http, ct);
        }

        if (await ValidateAsync(request, db, ct) is { } problem)
        {
            return problem.Answer();
        }

        var recipe = new Recipe { Id = id ?? Guid.NewGuid(), CreatedAt = clock.GetUtcNow() };
        Apply(request, recipe);
        db.Recipes.Add(recipe);
        await db.SaveChangesAsync(ct);
        return Results.Created($"/api/recipes/{recipe.Id}", ToDto(recipe, new Dictionary<Guid, Use>()));
    }

    private static readonly Dictionary<string, string> _ingredientsByFood = new() { ["ingredients"] = "foodId" };

    private static async Task<IResult> UpdateAsync(
        Guid id, SaveRecipeRequest request, SugaryDbContext db, HttpContext http, CancellationToken ct)
    {
        if (await db.Recipes.FindAsync([id], ct) is not { } recipe)
        {
            return Results.NotFound();
        }

        if (request.Loaded is { } loaded)
        {
            var merged = StaleEdits.Merge(http, loaded with { Loaded = null }, request with { Loaded = null },
                new SaveRecipeRequest(recipe.Name, recipe.CookedGrams, recipe.Servings,
                    [.. recipe.Ingredients.OrderBy(i => i.Position)]),
                _ingredientsByFood);
            if (merged.Value is not { } value)
            {
                return StaleEdits.Conflict(merged.Conflicts, ToDto(recipe, await UsesAsync(db, id, ct)));
            }

            request = value;
        }

        if (await ValidateAsync(request, db, ct) is { } problem)
        {
            return problem.Answer();
        }

        Apply(request, recipe);
        await db.SaveChangesAsync(ct);
        return Results.Ok(ToDto(recipe, await UsesAsync(db, id, ct)));
    }

    private record Use(int Count, DateTimeOffset Last);

    // How often she had each recipe, and when last: every recipe's, or the one asked for.
    private static async Task<IReadOnlyDictionary<Guid, Use>> UsesAsync(
        SugaryDbContext db, Guid? recipe, CancellationToken ct)
    {
        var eaten = await db.Meals.AsNoTracking()
            .SelectMany(meal => meal.Items, (meal, item) => new { item.RecipeId, meal.EatenAt })
            .Where(use => use.RecipeId != null && (recipe == null || use.RecipeId == recipe))
            .ToListAsync(ct);
        return eaten.GroupBy(use => use.RecipeId!.Value)
            .ToDictionary(group => group.Key, group => new Use(group.Count(), group.Max(use => use.EatenAt)));
    }

    // Meals that had a helping keep their own copy of its numbers, so removing it changes no log entry.
    private static async Task<IResult> DeleteAsync(Guid id, SugaryDbContext db, CancellationToken ct) =>
        await db.Recipes.Where(r => r.Id == id).ExecuteDeleteAsync(ct) > 0 ? Results.NoContent() : Results.NotFound();

    private static void Apply(SaveRecipeRequest request, Recipe recipe)
    {
        recipe.Name = request.Name!.Trim();
        recipe.CookedGrams = request.CookedGrams;
        recipe.Servings = request.Servings;
        recipe.Ingredients = [.. request.Ingredients!.Select((ingredient, position) => ingredient with { Position = position })];
    }

    private static RecipeDto ToDto(Recipe recipe, IReadOnlyDictionary<Guid, Use> uses)
    {
        var use = uses.GetValueOrDefault(recipe.Id);
        return new RecipeDto(
            recipe.Id, recipe.Name, recipe.CookedGrams, recipe.Servings,
            [.. recipe.Ingredients.OrderBy(i => i.Position)], use?.Count ?? 0, use?.Last);
    }

    private static async Task<Refusal?> ValidateAsync(SaveRecipeRequest request, SugaryDbContext db, CancellationToken ct)
    {
        if (Validate(request) is { } problem)
        {
            return problem;
        }

        var wanted = request.Ingredients!.Select(i => i.FoodId).Distinct().ToList();
        var kept = await db.Foods.Where(f => wanted.Contains(f.Id)).Select(f => f.Id).ToListAsync(ct);
        var gone = wanted.Except(kept).ToList();
        return gone.Count == 0
            ? null
            : new Refusal(RefusalCode.IngredientGone, "Every ingredient must be a food in the pantry.", ("foodIds", gone));
    }

    private static Refusal? Validate(SaveRecipeRequest request) => request switch
    {
        _ when string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > MaxName => new Refusal(
            RefusalCode.BadName, $"A recipe needs a name of at most {MaxName} characters.", ("max", MaxName)),
        // The yield is what turns the pot's carbs into a helping's, and there is one way to say it.
        { CookedGrams: null, Servings: null } or { CookedGrams: not null, Servings: not null } =>
            new Refusal(RefusalCode.RecipeWithoutYield,
                "A recipe needs either its cooked weight or how many servings it makes."),
        { CookedGrams: <= 0 or > MaxCookedGrams } => new Refusal(
            RefusalCode.CookedWeightOutOfRange, $"A cooked weight must be above 0 and at most {MaxCookedGrams}.",
            ("max", MaxCookedGrams)),
        { Servings: <= 0 or > MaxServings } => new Refusal(
            RefusalCode.ServingsOutOfRange, $"Servings must be above 0 and at most {MaxServings}.", ("max", MaxServings)),
        { Ingredients: null or { Count: 0 } } => new Refusal(
            RefusalCode.NoIngredients, "A recipe needs at least one ingredient."),
        { Ingredients.Count: > MaxIngredients } => new Refusal(
            RefusalCode.TooManyIngredients, $"A recipe takes at most {MaxIngredients} ingredients.",
            ("max", MaxIngredients)),
        _ when request.Ingredients.Any(i => i.Amount is <= 0 or > MaxAmount) => new Refusal(
            RefusalCode.AmountOutOfRange, $"An ingredient's amount must be above 0 and at most {MaxAmount}.",
            ("max", MaxAmount)),
        // Twice the same food would count it twice; she changes its amount instead.
        _ when request.Ingredients.DistinctBy(i => i.FoodId).Count() < request.Ingredients.Count =>
            new Refusal(RefusalCode.IngredientTwice, "A recipe takes each food once."),
        _ => null
    };
}