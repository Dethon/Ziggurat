using Domain.Tools.Sugary.Estimation;

namespace Domain.Tools.Sugary.Pantry;

// What she gave for a food she wants in the pantry: photos, a clip around it, her words.
public record PantryFoodInput(int PhotoCount, string? Description, string? Language, bool Filmed = false);

// What a pantry food's turn says to the agent. The served prompt is the meal estimate's and reaches
// every turn, so the instructions ride on this turn under one sentence saying it is the other job, as
// a label's do (LabelTurn); meal turns never carry them, and the served prompt stays what the eval
// measures.
public static class PantryFoodTurn
{
    private const string Lead =
        "This turn is not a meal to estimate: it is one food to keep in the person's pantry.";

    private const string Instructions =
        """
        The person has a food with no barcode to look up — loose, homemade, from a bakery or a market, or a pack whose table they could not photograph — and wants to keep it, so they can count it again by the numbers you give. They have type 1 diabetes and decide their insulin from these carbs, so give what the food is typically, and say in note what your numbers assume.

        Return:
        - understood: true only when you can tell which one food it is. Several foods, a whole meal, or nothing you can recognise is not understood.
        - name: a short name for the food, as they would look for it in their pantry; their own words for it when they gave some.
        - unit: "ml" for a drink or anything poured, otherwise "g".
        - carbsPer100g: the carbohydrates per 100 g (or per 100 ml) for a food they weigh or measure, such as bread, fruit, rice or a drink. When a nutrition table shows in a photo, transcribe its carbohydrate row (not the "of which sugars" row) rather than estimate. null for a food counted by the piece.
        - portionGrams: the amount they usually have, in grams or millilitres: what they said or showed, otherwise a typical portion. null when there is none.
        - portionCarbs: for a food counted by the piece (a pastry, a biscuit, a croquette), the carbohydrates in one piece, with carbsPer100g null. null otherwise.
        - note: one short sentence they must know to use the numbers, such as what recipe or size your estimate assumes, or that it is for the food cooked or dry. When not understood, what to add or show so you can tell. Otherwise null.
        """;

    public static string Text(PantryFoodInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var parts = new[]
        {
            Lead,
            Instructions,
            Pictures(input),
            string.IsNullOrWhiteSpace(input.Description) ? null : $"The person's description:\n{input.Description.Trim()}",
            $"Write name and note in {MealTurn.LanguageName(input.Language)}."
        };
        return string.Join("\n\n", parts.Where(p => p is not null));
    }

    // A meal turn's sentences (MealTurn.Pictures), said of a food: the send may give a model that only
    // sees pictures the clip's stills instead (ADR-0045).
    private static string Pictures(PantryFoodInput input)
    {
        var photos = input.PhotoCount switch
        {
            0 when input.Filmed => null,
            0 => "There is no photo, only the description below.",
            1 => "One photo of the food is attached.",
            var n => $"{n} photos of the same food are attached."
        };
        var video = !input.Filmed
            ? null
            : (photos is null ? "A video of the food is attached." : "A video of the same food is attached too.")
              + " If you are shown still frames instead, they were taken from that video.";
        return string.Join(' ', new[] { photos, video }.OfType<string>());
    }
}