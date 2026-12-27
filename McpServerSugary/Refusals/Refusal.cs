namespace McpServerSugary.Refusals;

// Why the server refuses a record, a figure read off them or somebody's log, as the value a rule answers with. The
// app says the code in the person's language, its facts filling the sentence; the detail is English, for whoever
// reads the wire and for an app from before its code. The rest is said by the status and what the app had asked for
// (errors.ts), with no code: an estimate, a label, a product nobody could look up, an export, nobody signed in. A
// save over a record changed elsewhere brings that record instead (StaleEdits).
public sealed record Refusal(
    RefusalCode Code, string Detail, params IReadOnlyList<(string Name, object? Value)> Facts);

// Every reason there is a Refusal for, on the wire in kebab case. Each is in
// Sugary.Client/src/cases/refusals.json with the facts it comes with, and worded by the app (errors.ts).
public enum RefusalCode
{
    // What was asked no longer fits the log, which another phone or another screen changed meanwhile.
    SessionRunning,
    MealGone,
    DayTaken,
    PenNotNewer,
    PenAfterReplacement,
    PeriodOverlaps,
    PeriodStillOpen,
    IngredientGone,
    FoodInUse,

    // A value no record of its kind can have.
    NoTime,
    NoDay,
    InFuture,
    EndsBeforeStart,
    BadName,
    NoteTooLong,
    UnknownWord,
    BloodOutOfRange,
    UnitsNotAboveZero,
    TooManyUnits,
    UnitsTooFine,
    SessionTooLong,
    NoItems,
    TooManyItems,
    CarbsOutOfOrder,
    BadPhoto,
    PenDaysOutOfRange,
    PeriodTooLong,
    DiagnosedBeforeBirth,
    HeightOutOfRange,
    WeightOutOfRange,
    FoodWithoutCarbs,
    DensityOutOfRange,
    PortionOutOfRange,
    PortionCarbsOutOfRange,
    BadBarcode,
    RecipeWithoutYield,
    CookedWeightOutOfRange,
    ServingsOutOfRange,
    NoIngredients,
    TooManyIngredients,
    AmountOutOfRange,
    IngredientTwice,
    BadSubscription,

    // The LibreLinkUp account, and the figures read from it.
    MissingCredentials,
    UnknownRegion,
    CredentialsRefused,
    StepRequired,
    NoConnections,
    UnknownConnection,
    RateLimited,
    Unavailable,
    NotLinked,
    LinkingOff,
    UnknownUnit,
    BadRange,
    BadWindow,
    WindowTooLong,
    BadPeriod,
    BadView,

    // Whose log a request may read, and a widget's address.
    SugaryNotYours,
    ViewingReadOnly,
    NotGranted,
    AccountsUnavailable,
    HouseholdSuspended,
    NoSession,
    BadWidgetRequest
}