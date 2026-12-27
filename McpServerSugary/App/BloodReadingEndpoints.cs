using McpServerSugary.Refusals;
using McpServerSugary.Store;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace McpServerSugary.App;

public record BloodReadingDto(Guid Id, double MgPerDl, DateTimeOffset MeasuredAt, string? Note);

// Both nullable so a missing one is refused with a sentence rather than stored as zero or as the first
// day of the calendar. Loaded is what the sheet opened with, on a change (StaleEdits).
public record SaveBloodReadingRequest(
    double? MgPerDl, DateTimeOffset? MeasuredAt, string? Note, SaveBloodReadingRequest? Loaded = null);

// Her finger-pricks, recorded by her, mostly when her sensor says she is low and her blood may not be.
public static class BloodReadingEndpoints
{
    public static void MapBloodReadingEndpoints(this IEndpointRouteBuilder api)
    {
        var readings = api.MapGroup("/blood-readings");
        readings.MapGet("/", ListAsync);
        readings.MapPost("/", CreateAsync);
        readings.MapPut("/{id:guid}", ReplaceAsync);
        readings.MapDelete("/{id:guid}", DeleteAsync);
    }

    // Newest first and paged, as doses are, and bounded to [from, to) when the Log or the curve asks
    // for the days it shows.
    private static async Task<IReadOnlyList<BloodReadingDto>> ListAsync(
        SugaryDbContext db, CancellationToken ct, DateTimeOffset? from = null, DateTimeOffset? to = null,
        int skip = 0, int take = 50)
    {
        var lower = from ?? DateTimeOffset.MinValue;
        var upper = to ?? DateTimeOffset.MaxValue;
        var rows = await db.BloodReadings.AsNoTracking()
            .Where(r => r.MeasuredAt >= lower && r.MeasuredAt < upper)
            .OrderByDescending(r => r.MeasuredAt)
            .Skip(Math.Max(0, skip))
            .Take(Math.Clamp(take, 1, 200))
            .ToListAsync(ct);
        return [.. rows.Select(ToDto)];
    }

    private static async Task<IResult> CreateAsync(
        SaveBloodReadingRequest request, SugaryDbContext db, HomeCalendar calendar, HttpContext http,
        CancellationToken ct, Guid? id = null)
    {
        if (id is { } named && await db.BloodReadings.IsKeptAsync(named, ct))
        {
            return await ReplaceAsync(named, request with { Loaded = null }, db, calendar, http, ct);
        }

        if (BloodReadingRules.Problem(request.MgPerDl, request.MeasuredAt, request.Note, calendar.Now) is { } problem)
        {
            return problem.Answer();
        }

        var reading = new BloodReading { Id = id ?? Guid.NewGuid() };
        Apply(request, reading);
        db.BloodReadings.Add(reading);
        await db.SaveChangesAsync(ct);
        return Results.Created($"/api/blood-readings/{reading.Id}", ToDto(reading));
    }

    private static async Task<IResult> ReplaceAsync(
        Guid id, SaveBloodReadingRequest request, SugaryDbContext db, HomeCalendar calendar, HttpContext http,
        CancellationToken ct)
    {
        if (await db.BloodReadings.FindAsync([id], ct) is not { } reading)
        {
            return Results.NotFound();
        }

        if (request.Loaded is { } loaded)
        {
            var merged = StaleEdits.Merge(http, Compared(loaded), Compared(request),
                new SaveBloodReadingRequest(reading.MgPerDl, reading.MeasuredAt, reading.Note));
            if (merged.Value is not { } value)
            {
                return StaleEdits.Conflict(merged.Conflicts, ToDto(reading));
            }

            request = value;
        }

        if (BloodReadingRules.Problem(request.MgPerDl, request.MeasuredAt, request.Note, calendar.Now) is { } problem)
        {
            return problem.Answer();
        }

        Apply(request, reading);
        await db.SaveChangesAsync(ct);
        return Results.Ok(ToDto(reading));
    }

    private static async Task<IResult> DeleteAsync(Guid id, SugaryDbContext db, CancellationToken ct) =>
        await db.BloodReadings.Where(r => r.Id == id).ExecuteDeleteAsync(ct) > 0
            ? Results.NoContent()
            : Results.NotFound();

    // A note as it would be kept.
    private static SaveBloodReadingRequest Compared(SaveBloodReadingRequest request) =>
        request with { Note = BloodReadingRules.Note(request.Note), Loaded = null };

    private static void Apply(SaveBloodReadingRequest request, BloodReading reading)
    {
        reading.MgPerDl = request.MgPerDl!.Value;
        reading.MeasuredAt = request.MeasuredAt!.Value;
        reading.Note = BloodReadingRules.Note(request.Note);
    }

    public static BloodReadingDto ToDto(BloodReading reading) =>
        new(reading.Id, reading.MgPerDl, reading.MeasuredAt, reading.Note);
}