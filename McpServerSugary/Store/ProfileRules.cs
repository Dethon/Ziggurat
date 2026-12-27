using Domain.DTOs.Sugary;
using Domain.Tools.Sugary;
using McpServerSugary.Refusals;

namespace McpServerSugary.Store;

// What makes a profile and a measurement ones the app keeps. Each problem is the refusal, or null.
// The bounds catch a slipped digit or a height typed in metres, not a clinical limit.
public static class ProfileRules
{
    // Her phone can be a day ahead of the home's calendar, travelling east.
    public const int FutureSlackDays = 1;

    public const double MinHeightCm = 30;
    public const double MaxHeightCm = 250;
    public const double MinWeightKg = 1;
    public const double MaxWeightKg = 400;

    // A word the API spells, or null for a word it does not; an absent word is no answer, not a wrong one.
    public static T? Word<T>(string? word) where T : struct, Enum =>
        Enum.GetValues<T>().Cast<T?>().FirstOrDefault(value => SugaryTables.Word(value!.Value) == word);

    public static Refusal? ProfileProblem(
        string? sex, string? diabetesType, DateOnly? diagnosedOn, DateOnly? bornOn, DateOnly today) =>
        (sex, diabetesType, diagnosedOn, bornOn) switch
        {
            ({ } word, _, _, _) when Word<Sex>(word) is null => new Refusal(
                RefusalCode.UnknownWord, "Sex is female or male.", ("field", "sex")),
            (_, { } word, _, _) when Word<DiabetesType>(word) is null => new Refusal(
                RefusalCode.UnknownWord, "A diabetes type is type1, type2, lada, mody, gestational or other.",
                ("field", "diabetesType")),
            (_, _, { } day, _) when day > today.AddDays(FutureSlackDays) => new Refusal(
                RefusalCode.InFuture, "A diagnosis can't be after today."),
            (_, _, _, { } born) when born > today.AddDays(FutureSlackDays) => new Refusal(
                RefusalCode.InFuture, "A birth date can't be after today."),
            (_, _, { } day, { } born) when day < born => new Refusal(
                RefusalCode.DiagnosedBeforeBirth, "A diagnosis can't be before the birth date."),
            _ => null
        };

    public static Refusal? MeasurementProblem(string? kind, DateOnly? on, double? value, DateOnly today) =>
        (Word<BodyMeasure>(kind), on, value) switch
        {
            (null, _, _) => new Refusal(
                RefusalCode.UnknownWord, "A measurement is height or weight.", ("field", "kind")),
            (_, null, _) => new Refusal(RefusalCode.NoDay, "A measurement needs the day it was taken."),
            (_, { } day, _) when day > today.AddDays(FutureSlackDays) => new Refusal(
                RefusalCode.InFuture, "A measurement can't be taken after today."),
            (BodyMeasure.Height, _, not (>= MinHeightCm and <= MaxHeightCm)) => new Refusal(
                RefusalCode.HeightOutOfRange, $"A height is between {MinHeightCm:0} and {MaxHeightCm:0} cm.",
                ("min", MinHeightCm), ("max", MaxHeightCm)),
            (BodyMeasure.Weight, _, not (>= MinWeightKg and <= MaxWeightKg)) => new Refusal(
                RefusalCode.WeightOutOfRange, $"A weight is between {MinWeightKg:0} and {MaxWeightKg:0} kg.",
                ("min", MinWeightKg), ("max", MaxWeightKg)),
            _ => null
        };

    // A day has one height and one weight: a second is a correction of the first, made on that one.
    public static Refusal DayTaken(BodyMeasure kind, DateOnly on) => new(
        RefusalCode.DayTaken, $"That day already has a {SugaryTables.Word(kind)}: change that one.",
        ("kind", SugaryTables.Word(kind)), ("on", on));
}