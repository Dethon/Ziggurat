using System.Globalization;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Sugary;
using Domain.Prompts;
using Domain.Tools.Satellites;
using Domain.Tools.Watches;

namespace Domain.Tools.Sugary.Watches;

// A glucose watch as one person sees it: whose sensor it watches is said in the reader's own words — left
// out for the person it is about, their folder under /sugary/people for anyone else — so writing back
// what was read keeps the subject whoever reads it.
public sealed record SeenGlucoseWatch(StoredGlucoseWatch Stored, WatchedPeople By) : IKeptWatch<GlucoseWatchSpec>
{
    public string Id => Stored.Id;

    public string AgentId => Stored.AgentId;

    public IReadOnlyList<string>? DeliverTo => Stored.DeliverTo;

    public string? UserId => Stored.UserId;

    // Read when it is asked for: a stored file that no longer reads can still be listed, replaced and removed.
    public GlucoseWatchSpec Spec
    {
        get
        {
            var spec = GlucoseWatchSpec.Parse(Stored.Spec) with { Enabled = Stored.Enabled };
            var person = By.PersonOf(Stored.SubjectUserId);
            return spec with { Triggers = [.. spec.Triggers.Select(t => t with { Person = person })] };
        }
    }
}

// Sugary as a keeper of watches: each is about one person's glucose, kept in Sugary's store and judged by
// Sugary on every poll.
//
// A glucose watch is about one person's sensor (its subject), so it is the business of that person,
// of whoever wrote it, and of whoever an owner let read everyone's Sugary log — nobody else in the
// household lists, reads, edits or removes it, and watching somebody else's sensor needs that grant
// when it is written. A call naming nobody is refused, as /sugary refuses it.
public sealed class SugaryWatchKeeper(
    IGlucoseWatches watches, IHouseholdVoices voices, TimeZoneInfo serverZone, TimeProvider time)
    : IWatchKeeper<GlucoseWatchSpec, SeenGlucoseWatch>
{
    private const string ForNobody =
        "This turn acts for nobody signed in, so it has no glucose watches: a glucose watch is about a person's "
        + "sensor, and a guest or a turn with no person behind it has none.";

    private const string NotGranted =
        "This turn's person may watch only their own glucose: another person's sensor is watched only by someone "
        + "an owner of the household lets read everyone's Sugary log, on the household's members page.";

    public string Skill => GlucoseWatchesSkill.Name;

    public string Original => "the stored watch";

    public GlucoseWatchSpec Parse(string content)
    {
        var spec = GlucoseWatchSpec.Parse(content);
        WatchSpec.CheckInsistent(spec.Effects.Select(e => (e as GlucoseAnnounceEffect)?.Insistent));
        return spec;
    }

    public async Task<FsResult<IReadOnlyList<string>>> ListAsync(FileSystemCaller caller, CancellationToken ct) =>
        await PeopleAsync(caller, ct) is { } people
            ? new FsResult<IReadOnlyList<string>>.Ok(
                [.. (await watches.ListAsync(people.Reader, people.Granted, ct)).Select(w => w.Id)])
            : Nobody<IReadOnlyList<string>>();

    public async Task<FsResult<WatchFound<SeenGlucoseWatch>>> FindAsync(FileSystemCaller caller, string id, CancellationToken ct)
    {
        if (await PeopleAsync(caller, ct) is not { } people)
        {
            return Nobody<WatchFound<SeenGlucoseWatch>>();
        }

        return new FsResult<WatchFound<SeenGlucoseWatch>>.Ok(await watches.FindAsync(people.Reader, id, ct) switch
        {
            null => new WatchFound<SeenGlucoseWatch>.Free(),
            var watch when people.Sees(watch) => new WatchFound<SeenGlucoseWatch>.Kept(new SeenGlucoseWatch(watch, people)),
            _ => new WatchFound<SeenGlucoseWatch>.OutOfView()
        });
    }

    public async Task<FsResult<JsonObject>> StatusAsync(FileSystemCaller caller, SeenGlucoseWatch watch, CancellationToken ct)
    {
        var (stored, people) = watch;
        var zone = await caller.Household.ZoneAsync(serverZone, ct);
        var conditions = (await watches.ConditionsAsync(people.Reader, stored.Id, ct)).ToDictionary(c => c.TriggerIndex);
        return new FsResult<JsonObject>.Ok(new JsonObject
        {
            ["createdAt"] = Stamp(stored.CreatedAt, zone),
            ["lastFiredAt"] = stored.LastFiredAt is { } fired ? Stamp(fired, zone) : null,
            ["enabled"] = stored.Enabled,
            ["spent"] = stored.Spent,
            ["subject"] = people.NameOf(stored.SubjectUserId),
            ["person"] = people.PersonOf(stored.SubjectUserId),
            // Null until the watch has been judged on a reading: nothing is known of it yet.
            ["triggers"] = new JsonArray([.. watch.Spec.Triggers.Select((trigger, index) => (JsonNode)new JsonObject
            {
                ["trigger"] = trigger.Kind,
                ["holds"] = conditions.TryGetValue(index, out var c) ? c.Holding : null,
                ["since"] = conditions.TryGetValue(index, out var h) && h is { Holding: true, HoldingSince: { } since }
                    ? Stamp(since, zone)
                    : null
            })])
        });
    }

    private static string Stamp(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    // Find whose sensor it watches and who its fire is for, check the satellites it names, and keep it.
    public async Task<FsResult<WatchWritten>> WriteAsync(
        FileSystemCaller caller, WatchWrite<GlucoseWatchSpec, SeenGlucoseWatch> write, CancellationToken ct)
    {
        if (await PeopleAsync(caller, ct) is not { } people)
        {
            return Nobody<WatchWritten>();
        }

        var writer = people.Reader;
        var existing = write.Replaces?.Stored;
        if (!SubjectOf(write.Spec, people, existing).TryGetValue(out var subject, out var refused))
        {
            return new FsResult<WatchWritten>.Err(refused);
        }

        var userId = write.Spec.UserId ?? writer.UserId;
        if (userId != writer.UserId && userId != subject && userId != existing?.UserId)
        {
            return FsError.Fail<WatchWritten>(ToolError.Codes.InvalidArgument,
                $"userId '{userId}' is neither the person writing this watch nor the person whose glucose it watches: "
                + "a glucose watch's fire runs for one of those two.",
                $"Leave userId out for this person ({writer.UserId})"
                + (subject == writer.UserId ? "." : $", or name the person it watches ({subject})."));
        }

        var spec = write.Spec with { UserId = userId };
        if (await CheckTargetsAsync(writer, spec, ct) is { } unreached)
        {
            return new FsResult<WatchWritten>.Err(unreached);
        }

        var stored = new StoredGlucoseWatch
        {
            Id = write.Id,
            SubjectUserId = subject,
            WriterUserId = existing?.WriterUserId ?? writer.UserId,
            AgentId = write.AgentId,
            Spec = (spec with { Triggers = [.. spec.Triggers.Select(t => t with { Person = null })] }).ToJson(),
            Enabled = spec.Enabled,
            Once = spec.Once,
            DeliverTo = spec.DeliverTo,
            UserId = userId,
            // Every write replaces it: the last writer's turn is who the prompts run as, and a write the
            // agent signed nothing for leaves the watch nobody's.
            Delegation = GlucoseWatchDelegation.KeptFor(caller.Delegation, writer, write.Id),
            CreatedAt = existing?.CreatedAt ?? time.GetUtcNow(),
            LastFiredAt = existing?.LastFiredAt,
            // A one-shot that fired stays spent while it is written off, and is armed again by a write
            // that turns it on.
            Spent = existing is { Spent: true } && !spec.Enabled
        };

        var kept = existing is null
            ? await watches.AddAsync(writer, stored, ct)
            : await watches.ReplaceAsync(writer, stored, ct);
        return kept
            ? new FsResult<WatchWritten>.Ok(new WatchWritten())
            : existing is null
                ? FsError.Fail<WatchWritten>(ToolError.Codes.AlreadyExists,
                    $"Watch '{write.Id}' was created by another write a moment ago.", ReadAgain)
                : FsError.Fail<WatchWritten>(ToolError.Codes.NotFound, RemovedMeanwhile(write.Id), ReadAgain);
    }

    public async Task<FsResult<WatchRemoved>> RemoveAsync(FileSystemCaller caller, SeenGlucoseWatch watch, CancellationToken ct) =>
        await watches.RemoveAsync(watch.By.Reader, watch.Id, ct)
            ? new FsResult<WatchRemoved>.Ok(new WatchRemoved("the glucose watch was removed"))
            : FsError.Fail<WatchRemoved>(ToolError.Codes.NotFound, RemovedMeanwhile(watch.Id), ReadAgain);

    private const string ReadAgain = "Glob /watchers and read it again before writing.";

    private static string RemovedMeanwhile(string id) => $"Watch '{id}' was removed by another write a moment ago.";

    // Whose sensor the watch watches: every trigger must name the same person. A trigger naming nobody
    // is the watch's own subject on a replace, the writer's own sensor on a new one. Who the household's people
    // are is said in the hint alone: a message is kept with the metrics the operator reads.
    private static FsResult<string> SubjectOf(GlucoseWatchSpec spec, WatchedPeople people, StoredGlucoseWatch? existing)
    {
        var writer = people.Reader;
        var subjects = new List<(int Index, string UserId)>();
        foreach (var (trigger, index) in spec.Triggers.Select((t, i) => (t, i)))
        {
            if (trigger.Person is not { } person)
            {
                subjects.Add((index, existing?.SubjectUserId ?? writer.UserId));
                continue;
            }

            if (people.OwnFolder == person)
            {
                subjects.Add((index, writer.UserId));
                continue;
            }

            if (!people.Granted)
            {
                return FsError.Fail<string>(ToolError.Codes.PermissionDenied, $"triggers[{index}].person: {NotGranted}");
            }

            if (people.Named(person) is not { } named)
            {
                return FsError.Fail<string>(ToolError.Codes.InvalidArgument,
                    $"triggers[{index}].person '{person}' names nobody.",
                    $"The people whose glucose can be watched are: {string.Join(", ", people.Folders.DefaultIfEmpty("none"))}. "
                    + "Leave person out for this person's own sensor.");
            }

            subjects.Add((index, named));
        }

        if (subjects.Select(s => s.UserId).Distinct(StringComparer.Ordinal).Count() > 1)
        {
            return FsError.Fail<string>(ToolError.Codes.InvalidArgument,
                $"{string.Join(", ", subjects.Select(s => $"triggers[{s.Index}]"))} name more than one person's sensor: "
                + "a glucose watch watches one person.",
                string.Join(", ", subjects.Select(s => $"triggers[{s.Index}]: {people.PersonOf(s.UserId) ?? "this person"}"))
                + ". Write one watch for each person.");
        }

        var subject = subjects[0].UserId;
        return subject != writer.UserId && !people.Granted
            ? FsError.Fail<string>(ToolError.Codes.PermissionDenied, NotGranted)
            : new FsResult<string>.Ok(subject);
    }

    // No target rings on the people's own channels and needs no voice server.
    private async Task<ToolErrorResult?> CheckTargetsAsync(Account writer, GlucoseWatchSpec spec, CancellationToken ct)
    {
        var targeted = spec.Effects
            .Index()
            .Select(e => (e.Index, (e.Item as GlucoseAnnounceEffect)?.Target))
            .Where(e => e.Target is not null)
            .ToList();
        if (targeted.Count == 0)
        {
            return null;
        }

        var check = await TargetCheck.OfAsync(
            voices.For(writer.TenantId).Satellites, [.. targeted.Select(e => TargetCheck.Read(e.Target!))], ct);
        return check.Refusal($"effects[{targeted[check.Index].Index}].target", "The watch was not written.", TargetAdvice);
    }

    private static string TargetAdvice(TargetReach reach) => reach switch
    {
        TargetReach.HubAway or TargetReach.HubFailed =>
            "Try again in a moment, or leave target out to ring the alarm on the person's own channels instead.",
        TargetReach.TokenRefused =>
            "Sugary's credential for the voice relay was refused; that is the deployment's to fix, not the file's. "
            + "Leave target out to ring on the person's own channels.",
        _ => "Name one by its id or its room, or leave target out to ring on the person's own channels."
    };

    // The caller's household's people as the call proved it, and whether the caller may see everyone's
    // glucose; null for a call that acts for nobody signed in. A call that proved no household, or another
    // than the caller's, holds no grant and names nobody else.
    private static async Task<WatchedPeople?> PeopleAsync(FileSystemCaller caller, CancellationToken ct) =>
        Principal.Of(caller.Conversation)?.Account is not { } reader ? null
        : caller.Household is { } household && household.Id == reader.TenantId
            ? new WatchedPeople(reader, (await household.SugaryPeopleAsync(ct)).People)
            : new WatchedPeople(reader, []);

    private static FsResult<T> Nobody<T>() where T : class => FsError.Fail<T>(ToolError.Codes.PermissionDenied, ForNobody);
}