using Domain.DTOs.Sugary;
using McpServerSugary.Refusals;
using McpServerSugary.Store;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace McpServerSugary.App;

public record FoodDto(
    Guid Id,
    string Name,
    double? CarbsPer100g,
    string Unit,
    double? PortionGrams,
    double? PortionCarbs,
    string? Barcode,
    ItemSource Source,
    int Uses,
    DateTimeOffset? LastUsedAt);

public record SaveFoodRequest(
    string? Name,
    double? CarbsPer100g,
    string? Unit,
    double? PortionGrams,
    double? PortionCarbs,
    string? Barcode,
    ItemSource Source,
    // What the sheet opened with, on a change (StaleEdits).
    SaveFoodRequest? Loaded = null);

// The household's foods, ported from the standalone app as they were and shared by everyone in it.
public static class FoodEndpoints
{
    private const int MaxName = 200;
    private const double MaxDensity = 100;
    private const double MaxAmount = 5000;
    private const double MaxCarbs = 2000;

    public static void MapFoodEndpoints(this IEndpointRouteBuilder api)
    {
        var foods = api.MapGroup("/foods");
        foods.MapGet("/", ListAsync);
        foods.MapPost("/", CreateAsync);
        foods.MapPut("/{id:guid}", UpdateAsync);
        foods.MapDelete("/{id:guid}", DeleteAsync);
    }

    // The whole kitchen, most recently eaten first by the person asking (their own meals are the
    // ones counted), and the picker filters it as they type.
    private static async Task<IReadOnlyList<FoodDto>> ListAsync(SugaryDbContext db, CancellationToken ct)
    {
        var foods = await db.Foods.AsNoTracking().ToListAsync(ct);
        var eaten = await db.Meals.AsNoTracking()
            .SelectMany(meal => meal.Items, (meal, item) => new { item.FoodId, meal.EatenAt })
            .Where(use => use.FoodId != null)
            .ToListAsync(ct);
        var uses = eaten.GroupBy(use => use.FoodId!.Value)
            .ToDictionary(group => group.Key, group => (Count: group.Count(), Last: group.Max(use => use.EatenAt)));

        return [.. foods
            .Select(food => uses.TryGetValue(food.Id, out var use)
                ? ToDto(food, use.Count, use.Last)
                : ToDto(food, 0, null))
            .OrderByDescending(food => food.LastUsedAt ?? DateTimeOffset.MinValue)
            .ThenBy(food => food.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    private static async Task<IResult> CreateAsync(
        SaveFoodRequest request, SugaryDbContext db, TimeProvider clock, HttpContext http, CancellationToken ct,
        Guid? id = null)
    {
        if (id is { } named && await db.Foods.IsKeptAsync(named, ct))
        {
            return await UpdateAsync(named, request with { Loaded = null }, db, http, ct);
        }

        if (Validate(request) is { } problem)
        {
            return problem.Answer();
        }

        var food = new Food { Id = id ?? Guid.NewGuid(), CreatedAt = clock.GetUtcNow() };
        Apply(request, food);
        db.Foods.Add(food);
        await db.SaveChangesAsync(ct);
        return Results.Created($"/api/foods/{food.Id}", ToDto(food, 0, null));
    }

    private static async Task<IResult> UpdateAsync(
        Guid id, SaveFoodRequest request, SugaryDbContext db, HttpContext http, CancellationToken ct)
    {
        if (await db.Foods.FindAsync([id], ct) is not { } food)
        {
            return Results.NotFound();
        }

        if (request.Loaded is { } loaded)
        {
            var merged = StaleEdits.Merge(http, loaded with { Loaded = null }, request with { Loaded = null },
                new SaveFoodRequest(food.Name, food.CarbsPer100g, food.Unit, food.PortionGrams, food.PortionCarbs,
                    food.Barcode, food.Source));
            if (merged.Value is not { } value)
            {
                return StaleEdits.Conflict(merged.Conflicts, ToDto(food, 0, null));
            }

            request = value;
        }

        if (Validate(request) is { } problem)
        {
            return problem.Answer();
        }

        Apply(request, food);
        await db.SaveChangesAsync(ct);
        return Results.Ok(ToDto(food, 0, null));
    }

    // Meals that used the food keep their own copy of its numbers, so removing it changes no log entry.
    // A recipe counts with it as it is now, so a food a recipe uses stays until the recipe lets it go;
    // the app says which recipes, and this is the backstop.
    private static async Task<IResult> DeleteAsync(Guid id, SugaryDbContext db, CancellationToken ct)
    {
        if (await db.Recipes.AnyAsync(r => r.Ingredients.Any(i => i.FoodId == id), ct))
        {
            return new Refusal(RefusalCode.FoodInUse, "A recipe uses this food.").Answer(StatusCodes.Status409Conflict);
        }

        return await db.Foods.Where(f => f.Id == id).ExecuteDeleteAsync(ct) > 0 ? Results.NoContent() : Results.NotFound();
    }

    private static void Apply(SaveFoodRequest request, Food food)
    {
        food.Name = request.Name!.Trim();
        food.CarbsPer100g = request.CarbsPer100g;
        food.Unit = request.Unit ?? "g";
        food.PortionGrams = request.PortionGrams;
        food.PortionCarbs = request.PortionCarbs;
        food.Barcode = string.IsNullOrWhiteSpace(request.Barcode) ? null : request.Barcode.Trim();
        food.Source = request.Source;
    }

    private static FoodDto ToDto(Food food, int uses, DateTimeOffset? lastUsedAt) => new(
        food.Id, food.Name, food.CarbsPer100g, food.Unit, food.PortionGrams, food.PortionCarbs, food.Barcode,
        food.Source, uses, lastUsedAt);

    private static Refusal? Validate(SaveFoodRequest request) => request switch
    {
        _ when string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > MaxName => new Refusal(
            RefusalCode.BadName, $"A food needs a name of at most {MaxName} characters.", ("max", MaxName)),
        { CarbsPer100g: null, PortionCarbs: null } => new Refusal(
            RefusalCode.FoodWithoutCarbs, "A food needs its carbs per 100, or the carbs of a usual portion."),
        { CarbsPer100g: < 0 or > MaxDensity } => new Refusal(
            RefusalCode.DensityOutOfRange, $"Carbs per 100 must be between 0 and {MaxDensity}.", ("max", MaxDensity)),
        { PortionGrams: <= 0 or > MaxAmount } => new Refusal(
            RefusalCode.PortionOutOfRange, $"A usual portion must be above 0 and at most {MaxAmount}.", ("max", MaxAmount)),
        { PortionCarbs: < 0 or > MaxCarbs } => new Refusal(
            RefusalCode.PortionCarbsOutOfRange, $"A portion's carbs must be between 0 and {MaxCarbs}.", ("max", MaxCarbs)),
        { Unit: not (null or "g" or "ml") } => new Refusal(
            RefusalCode.UnknownWord, "The unit must be g or ml.", ("field", "unit")),
        { Barcode: { } barcode } when !string.IsNullOrWhiteSpace(barcode) && !Barcodes.IsValid(barcode.Trim()) =>
            Barcodes.Bad,
        _ when !Enum.IsDefined(request.Source) => new Refusal(
            RefusalCode.UnknownWord, "Unknown source.", ("field", "source")),
        _ => null
    };
}

public static class Barcodes
{
    public static readonly Refusal Bad = new(RefusalCode.BadBarcode, "That is not a product barcode.");

    public static bool IsValid(string barcode) => barcode.Length is >= 8 and <= 14 && barcode.All(char.IsAsciiDigit);
}