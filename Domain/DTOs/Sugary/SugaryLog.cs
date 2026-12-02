namespace Domain.DTOs.Sugary;

// Where an item's numbers came from. Only an estimate is the model's; the other three are ground
// truth she supplied (a label read, a barcode looked up, a number typed).
public enum ItemSource
{
    Estimate,
    Label,
    Barcode,
    Manual
}

// Whether her glucose ended in range after the meal, recorded afterwards.
public enum MealOutcome
{
    Unknown,
    Low,
    InRange,
    High
}

// What kind of insulin a dose was: rapid-acting (a meal or a correction) or long-acting.
public enum DoseKind
{
    Rapid,
    Basal
}

// What she did: the two she does most, by their own kinds, and anything else under a name she gives it.
public enum ExerciseKind
{
    Walk,
    Gym,
    Other
}

// How sure the estimate was of one item. Only an estimated item has one.
public enum ItemConfidence
{
    Low,
    Medium,
    High
}

// A range of carbohydrate in grams: the lowest plausible, the best guess, the highest plausible.
public sealed record CarbRange(double Low, double Best, double High);

// One food in a saved meal, as it was finally logged. Position is zero-based within the meal.
public sealed record LoggedItem(
    int Position,
    string Name,
    string? Portion,
    double? Amount,
    double? CarbsPer100,
    CarbRange Carbs,
    ItemSource Source,
    ItemConfidence? Confidence,
    bool Edited,
    Guid? FoodId);

// A saved meal. Carbs is the items' total; FirstEstimate is what the model first said for the items
// it estimated, before any answer or correction.
public sealed record LoggedMeal(
    Guid Id,
    DateTimeOffset EatenAt,
    CarbRange Carbs,
    CarbRange? FirstEstimate,
    MealOutcome Outcome,
    string? Notes,
    IReadOnlyList<LoggedItem> Items);

// A dose of insulin she recorded taking: her record of what she injected, never a recommendation.
// MealIds are the meals it was taken for, none where she linked none: one bolus can cover several.
public sealed record LoggedDose(
    Guid Id,
    DateTimeOffset TakenAt,
    double Units,
    DoseKind Kind,
    IReadOnlyList<Guid> MealIds,
    string? Note);

// A session of exercise she recorded: a walk, the gym, or another kind under the name she gave it,
// with no end while it is running.
public sealed record LoggedExercise(
    Guid Id,
    ExerciseKind Kind,
    string? Name,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    string? Note);

// A finger-prick she took with a meter, in mg/dL: apart from her sensor's readings.
public sealed record LoggedBloodReading(Guid Id, DateTimeOffset At, double MgPerDl, string? Note);

// A period as she recorded it: days on her calendar, with no end while it is still going.
public sealed record LoggedPeriod(Guid Id, DateOnly Start, DateOnly? End);

// What she wrote about one day of her calendar.
// Flow and symptoms are the server's codes (spotting/light/medium/heavy; cramps, headache…), unsaid null and empty.
public sealed record LoggedDayNote(DateOnly Day, string Text, string? Flow = null, IReadOnlyList<string>? Symptoms = null);

// A food from her own list. Amounts are in its unit (g or ml), carbs per 100 of that unit.
public sealed record SavedFood(
    Guid Id,
    string Name,
    double? CarbsPer100,
    string Unit,
    double? PortionAmount,
    double? PortionCarbs,
    string? Barcode,
    ItemSource Source);
// Whether she is a woman or a man, as she said it: the Cycle tab is a woman's.
public enum Sex
{
    Female,
    Male
}

// Which diabetes she was diagnosed with, as she said it.
public enum DiabetesType
{
    Type1,
    Type2,
    Lada,
    Mody,
    Gestational,
    Other
}

// What a body measurement measures: a height in centimetres, a weight in kilograms.
public enum BodyMeasure
{
    Height,
    Weight
}

// Who she is, each field null where she has not said: never a default standing in for her answer.
public sealed record LoggedProfile(Sex? Sex, DiabetesType? DiabetesType, DateOnly? DiagnosedOn, DateOnly? BornOn)
{
    public static readonly LoggedProfile Unsaid = new(null, null, null, null);
}

// A height (cm) or a weight (kg) she recorded on a day of her calendar.
public sealed record LoggedMeasurement(Guid Id, BodyMeasure Kind, DateOnly On, double Value);

// An insulin pen she opened: which insulin, of which kind, the day she first used it, how many days it
// lasts open, and the day she replaced it with the next one (null for the pen she uses now).
public sealed record LoggedPen(Guid Id, DoseKind Kind, string Insulin, DateOnly OpenedOn, int Days, DateOnly? ReplacedOn);