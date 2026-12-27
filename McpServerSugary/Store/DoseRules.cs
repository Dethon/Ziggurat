using Domain.DTOs.Sugary;
using Domain.Tools.Sugary;
using McpServerSugary.Refusals;

namespace McpServerSugary.Store;

// What makes a dose one the log keeps, however it arrives: on its own or saved with a meal. Each
// answer is the refusal, or null. The bounds catch a slipped digit, not a clinical
// limit, and they refuse rather than round or clamp: the number kept is always the one she typed.
public static class DoseRules
{
    public const double MaxUnits = 100;
    private const int MaxNoteLength = 200;

    public static readonly Refusal NoTime = new(RefusalCode.NoTime, "A dose needs the time it was taken.");

    public static Refusal? Problem(double? units, DoseKind? kind, string? note) => units switch
    {
        null or <= 0 or double.NaN => new Refusal(
            RefusalCode.UnitsNotAboveZero, "A dose needs a number of units above 0."),
        > MaxUnits => new Refusal(
            RefusalCode.TooManyUnits, $"A dose can be at most {MaxUnits:0} units.", ("max", MaxUnits)),
        { } value when Math.Round(value, 2) != value => new Refusal(
            RefusalCode.UnitsTooFine, "Units can have at most two decimals."),
        _ when kind is null => new Refusal(RefusalCode.UnknownWord, "A dose is rapid or basal.", ("field", "kind")),
        _ when note?.Trim().Length > MaxNoteLength => new Refusal(
            RefusalCode.NoteTooLong, $"A note can be at most {MaxNoteLength} characters.", ("max", MaxNoteLength)),
        _ => null
    };

    // Which of the meals she picked are no longer in her log: the others are still the dose's.
    public static Refusal? Gone(IReadOnlyList<Guid> meals) => meals.Count == 0
        ? null
        : new Refusal(RefusalCode.MealGone, "There is no such meal to link the dose to.", ("mealIds", meals));

    // The kind as the API spells it ("rapid", "basal"); anything else is no kind at all, so a typo
    // is refused by a rule rather than failing to bind.
    public static DoseKind? Kind(string? word) =>
        Enum.GetValues<DoseKind>().Cast<DoseKind?>().FirstOrDefault(kind => SugaryTables.Word(kind!.Value) == word);

    public static string? Note(string? note) => string.IsNullOrWhiteSpace(note) ? null : note.Trim();
}