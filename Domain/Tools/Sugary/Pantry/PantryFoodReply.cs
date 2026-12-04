using System.Text.Json;
using System.Text.Json.Serialization;
using Domain.Tools.Sugary.Estimation;

namespace Domain.Tools.Sugary.Pantry;

// A food as the pantry keeps it: weighed by its carbs per 100 (with her usual amount, when there is
// one), or counted by the piece by the carbs of one.
public record PantryFood(
    string Name, double? CarbsPer100g, string Unit, double? PortionGrams, double? PortionCarbs, string? Note);

public abstract record PantryFoodReading
{
    private PantryFoodReading()
    {
    }

    public sealed record Estimated(PantryFood Food) : PantryFoodReading;

    // Not one food the model could give numbers for; the reason is hers to read, or none for the app
    // to word in her language.
    public sealed record NotUnderstood(string? Reason) : PantryFoodReading;
}

// Reads a pantry food's answer against the schema its turn asked for, whole or not at all, and keeps
// only numbers the pantry would take (FoodEndpoints.Validate's bounds): anything else is refused with
// the model's reason rather than offered as a food she might count against.
public static class PantryFoodReply
{
    private const double MaxAmount = 5000;
    private const double MaxCarbs = 2000;
    private static readonly string[] _units = ["g", "ml"];

    private static readonly JsonSerializerOptions _strict = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict
    };

    public static PantryFoodReading Read(string reply)
    {
        ModelFood? food;
        try
        {
            food = JsonSerializer.Deserialize<ModelFood>(reply, _strict);
        }
        catch (JsonException e)
        {
            throw Unreadable(e);
        }

        if (food is null || !_units.Contains(food.Unit))
        {
            throw Unreadable();
        }

        var note = Blank(food.Note);
        if (!food.Understood || Blank(food.Name) is not { } name)
        {
            return new PantryFoodReading.NotUnderstood(note);
        }

        return food switch
        {
            { CarbsPer100g: >= 0 and <= 100 } => new PantryFoodReading.Estimated(new PantryFood(
                name, food.CarbsPer100g, food.Unit, food.PortionGrams is > 0 and <= MaxAmount ? food.PortionGrams : null,
                null, note)),
            { CarbsPer100g: null, PortionCarbs: >= 0 and <= MaxCarbs } => new PantryFoodReading.Estimated(
                new PantryFood(name, null, "g", null, food.PortionCarbs, note)),
            _ => new PantryFoodReading.NotUnderstood(note)
        };
    }

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static UnreadableEstimateException Unreadable(Exception? inner = null) =>
        new("The model returned an answer that could not be read.", inner);

    private sealed record ModelFood(
        bool Understood,
        string? Name,
        string Unit,
        double? CarbsPer100g,
        double? PortionGrams,
        double? PortionCarbs,
        string? Note);
}