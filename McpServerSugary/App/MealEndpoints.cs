using Domain.DTOs.Sugary;
using McpServerSugary.Refusals;
using McpServerSugary.Store;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace McpServerSugary.App;

public record MealDto(
    Guid Id,
    DateTimeOffset EatenAt,
    string? Notes,
    MealOutcome Outcome,
    bool HasPhoto,
    Interval? FirstEstimate,
    IReadOnlyList<MealItem> Items,
    IReadOnlyList<LinkedDose> Doses);

// A dose linked to a meal, as much of it as the Log needs to show the meal's insulin. Shared says it
// was for other meals too, whose insulin it also is, whole.
public record LinkedDose(Guid Id, double Units, DoseKind Kind, bool Shared = false);

public record SaveMealRequest(
    DateTimeOffset EatenAt,
    string? Notes,
    MealOutcome Outcome,
    string? Photo,
    Interval? FirstEstimate,
    IReadOnlyList<MealItem>? Items,
    MealDoseRequest? Dose = null,
    // What the sheet opened with, on a change (StaleEdits): its photo and dose are not compared.
    SaveMealRequest? Loaded = null);

// The rapid insulin she took for a meal, noted as she saves it. Only units and a note: it is rapid
// and taken at the meal's time by definition, and she can change either from the Log afterwards.
public record MealDoseRequest(double? Units, string? Note);

// Her log as the app keeps it, ported from the standalone app as it was. Saving, editing a portion
// and recording how her glucose went are all a whole meal sent again; a meal's doses are not part
// of that, and change only through their own routes.
public static class MealEndpoints
{
    private const string PhotoPrefix = "data:image/jpeg;base64,";
    private const int MaxPhotoBytes = 400 * 1024;

    public static void MapMealEndpoints(this IEndpointRouteBuilder api)
    {
        var meals = api.MapGroup("/meals");
        meals.MapGet("/", ListAsync);
        meals.MapPost("/", CreateAsync);
        meals.MapPut("/{id:guid}", UpdateAsync);
        meals.MapDelete("/{id:guid}", DeleteAsync);
        meals.MapGet("/{id:guid}/photo", PhotoAsync);
    }

    // Newest first and paged, and bounded to [from, to) when the Glucose tab asks for its period, as
    // doses and exercise are.
    private static async Task<IReadOnlyList<MealDto>> ListAsync(
        SugaryDbContext db, CancellationToken ct, DateTimeOffset? from = null, DateTimeOffset? to = null,
        int skip = 0, int take = 50)
    {
        var lower = from ?? DateTimeOffset.MinValue;
        var upper = to ?? DateTimeOffset.MaxValue;
        var rows = await db.Meals.AsNoTracking()
            .Where(m => m.EatenAt >= lower && m.EatenAt < upper)
            .OrderByDescending(m => m.EatenAt)
            .Skip(Math.Max(0, skip))
            .Take(Math.Clamp(take, 1, 200))
            .Select(m => new
            {
                m.Id,
                m.EatenAt,
                m.Notes,
                m.Outcome,
                HasPhoto = m.Photo != null,
                m.FirstEstimate,
                m.Items
            })
            .ToListAsync(ct);
        var doses = await LinkedAsync(db, [.. rows.Select(m => m.Id)], ct);
        return [.. rows.Select(m => new MealDto(
            m.Id, m.EatenAt, m.Notes, m.Outcome, m.HasPhoto, m.FirstEstimate, InOrder(m.Items),
            doses[m.Id].ToList()))];
    }

    // One sent again after its answer was lost (SentAgain) is whole again, its photo, first estimate and insulin too.
    private static async Task<IResult> CreateAsync(
        SaveMealRequest request, SugaryDbContext db, CancellationToken ct, Guid? id = null)
    {
        // A refused dose refuses the whole save, so the meal is never kept without the dose she meant
        // to record with it.
        if ((Validate(request) ?? DoseProblem(request.Dose)) is { } problem)
        {
            return problem.Answer();
        }

        var kept = id is null ? null : await db.Meals.FindAsync([id], ct);
        var meal = kept ?? db.Meals.Add(new Meal { Id = id ?? Guid.NewGuid() }).Entity;
        meal.Photo = DecodePhoto(request.Photo);
        // The first estimate is a record of what happened, so it is set here and never edited.
        meal.FirstEstimate = request.FirstEstimate;
        Apply(request, meal);
        // Beside the meal before the one save, which is one transaction: both are kept or neither is.
        await NoteDoseAsync(request.Dose, meal, db, ct);
        await db.SaveChangesAsync(ct);
        return Results.Created($"/api/meals/{meal.Id}", await AsSavedAsync(meal, db, ct));
    }

    private static async Task NoteDoseAsync(MealDoseRequest? taken, Meal meal, SugaryDbContext db, CancellationToken ct)
    {
        var id = DoseOf(meal.Id);
        var dose = await db.Doses.FindAsync([id], ct);
        if (taken is null)
        {
            if (dose is not null)
            {
                db.Doses.Remove(dose);
            }

            return;
        }

        dose ??= db.Doses.Add(new Dose { Id = id }).Entity;
        dose.TakenAt = meal.EatenAt;
        dose.Units = taken.Units!.Value;
        dose.Kind = DoseKind.Rapid;
        dose.Note = DoseRules.Note(taken.Note);
        dose.MealIds = [meal.Id];
    }

    // The dose saved with a meal has an id read off the meal's, so the meal sent again finds it.
    private static Guid DoseOf(Guid meal)
    {
        var bytes = meal.ToByteArray();
        bytes[^1] ^= 1;
        return new Guid(bytes);
    }

    private static async Task<IResult> UpdateAsync(
        Guid id, SaveMealRequest request, SugaryDbContext db, HttpContext http, CancellationToken ct)
    {
        if (await db.Meals.FindAsync([id], ct) is not { } meal)
        {
            return Results.NotFound();
        }

        if (request.Loaded is { } loaded)
        {
            var merged = StaleEdits.Merge(http, Compared(loaded), Compared(request),
                new SaveMealRequest(meal.EatenAt, meal.Notes, meal.Outcome, null, meal.FirstEstimate, InOrder(meal.Items)));
            if (merged.Value is not { } value)
            {
                return StaleEdits.Conflict(merged.Conflicts, await AsSavedAsync(meal, db, ct));
            }

            request = value with { Photo = request.Photo, Dose = request.Dose };
        }

        if (Validate(request) is { } problem)
        {
            return problem.Answer();
        }

        Apply(request, meal);
        // An edit that sends no photo keeps the one already stored.
        meal.Photo = DecodePhoto(request.Photo) ?? meal.Photo;
        await db.SaveChangesAsync(ct);
        return Results.Ok(await AsSavedAsync(meal, db, ct));
    }

    private static async Task<MealDto> AsSavedAsync(Meal meal, SugaryDbContext db, CancellationToken ct) =>
        ToDto(meal, (await LinkedAsync(db, [meal.Id], ct))[meal.Id].ToList());

    private static SaveMealRequest Compared(SaveMealRequest request) => request with { Photo = null, Dose = null, Loaded = null };

    // A dose is a fact of what she injected, so it outlives a meal logged wrongly: the meal comes off
    // its list in the same transaction the meal goes in, and any other meal it was for keeps it.
    private static async Task<IResult> DeleteAsync(Guid id, SugaryDbContext db, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var linked = await db.Doses.Where(d => d.MealIds.Contains(id)).ToListAsync(ct);
        linked.ForEach(dose => dose.MealIds = [.. dose.MealIds.Where(meal => meal != id)]);
        await db.SaveChangesAsync(ct);
        if (await db.Meals.Where(m => m.Id == id).ExecuteDeleteAsync(ct) == 0)
        {
            return Results.NotFound();
        }

        await transaction.CommitAsync(ct);
        return Results.NoContent();
    }

    // The doses linked to these meals, one query for the lot.
    private static async Task<ILookup<Guid, LinkedDose>> LinkedAsync(
        SugaryDbContext db, IReadOnlyList<Guid> meals, CancellationToken ct)
    {
        var doses = await db.Doses.AsNoTracking()
            .Where(d => d.MealIds.Any(meal => meals.Contains(meal)))
            .OrderBy(d => d.TakenAt)
            .ToListAsync(ct);
        return doses
            .SelectMany(d => d.MealIds.Where(meals.Contains)
                .Select(meal => (meal, linked: new LinkedDose(d.Id, d.Units, d.Kind, d.MealIds.Count > 1))))
            .ToLookup(entry => entry.meal, entry => entry.linked);
    }

    private static Refusal? DoseProblem(MealDoseRequest? dose) =>
        dose is null ? null : DoseRules.Problem(dose.Units, DoseKind.Rapid, dose.Note);

    private static async Task<IResult> PhotoAsync(Guid id, SugaryDbContext db, CancellationToken ct) =>
        await db.Meals.Where(m => m.Id == id).Select(m => m.Photo).FirstOrDefaultAsync(ct) is { } photo
            ? Results.File(photo, "image/jpeg")
            : Results.NotFound();

    private static void Apply(SaveMealRequest request, Meal meal)
    {
        meal.EatenAt = request.EatenAt;
        meal.Notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim();
        meal.Outcome = request.Outcome;
        meal.Items = [.. request.Items!.Select((item, position) => item with { Name = item.Name.Trim(), Position = position })];
        MealRules.Total(meal);
    }

    private static MealDto ToDto(Meal meal, IReadOnlyList<LinkedDose> doses) =>
        new(meal.Id, meal.EatenAt, meal.Notes, meal.Outcome, meal.Photo is not null, meal.FirstEstimate,
            InOrder(meal.Items), doses);

    private static IReadOnlyList<MealItem> InOrder(IEnumerable<MealItem> items) => [.. items.OrderBy(i => i.Position)];

    private static Refusal? Validate(SaveMealRequest request) =>
        MealRules.MealProblem(request.Items, request.FirstEstimate, request.Notes, request.Outcome)
        ?? (request.Photo is not null && DecodePhoto(request.Photo) is null
            ? new Refusal(RefusalCode.BadPhoto, "The photo must be a JPEG data URL under 400 KB.")
            : null);

    private static byte[]? DecodePhoto(string? dataUrl)
    {
        if (dataUrl?.StartsWith(PhotoPrefix, StringComparison.Ordinal) is not true)
        {
            return null;
        }

        var buffer = new byte[MaxPhotoBytes];
        return Convert.TryFromBase64String(dataUrl[PhotoPrefix.Length..], buffer, out var written) && written > 0
            ? buffer[..written]
            : null;
    }
}