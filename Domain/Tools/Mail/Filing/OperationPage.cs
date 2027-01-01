using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.DTOs.Mail;
using Domain.Tools.Mail.Contacts;

namespace Domain.Tools.Mail.Filing;

// An operation as its run answers it and as its file under operations/ holds it: how far it got, and what was where.
public static class OperationPage
{
    private const string FolderNoLongerThere = "(a folder no longer there)";
    private const string TheTop = "(the top)";

    // In the order they are told, with what each means where it is not that the change was made.
    private static readonly IReadOnlyList<(MailStepState State, string Name, string? Means)> _states =
    [
        (MailStepState.Done, "done", null),
        (MailStepState.Waiting, "to_go", null),
        (MailStepState.Asked, "unsure", "asked for with no answer yet: the next reading of the mailbox tells whether they were made"),
        (MailStepState.ChangedSince, "changed_since", "changed by somebody since, or a new folder that holds something by now, and left as they are"),
        (MailStepState.Gone, "gone", "no longer in the mailbox"),
        (MailStepState.FolderGone, "folder_gone", "left where they are, since the folder they were to go to is no longer there"),
        (MailStepState.Refused, "refused", "refused by whoever keeps the mailbox")
    ];

    // `at`: the mailbox's own directory, whole.
    public static JsonObject Summary(MailOperation operation, string at, TimeZoneInfo zone, int left = 0)
    {
        var id = MailNames.OperationOf(operation.Number);
        var state = operation switch
        {
            { EndedAt: null } => "going on",
            { StoppedBy: not null } => "stopped",
            _ => "ended"
        };
        var told = new JsonObject
        {
            ["operation"] = id,
            ["what"] = operation.What,
            ["state"] = state,
            ["started"] = Written(operation.StartedAt, zone)
        };
        if (operation.EndedAt is { } ended)
        {
            told["ended"] = Written(ended, zone);
        }

        foreach (var (step, name, _) in _states.Where(one => one.State == MailStepState.Done || CountOf(operation, one.State) > 0))
        {
            told[name] = CountOf(operation, step);
        }

        if (left > 0)
        {
            told["more_match"] = left;
        }

        var notes = new[]
            {
                WhyOf(operation, at, id),
                left > 0 ? $"{left} more match and were not taken: run the same again for the next." : null
            }
            .Concat(_states.Where(one => one.Means is not null && CountOf(operation, one.State) > 0).Select(one => $"{one.Name}: {one.Means}."))
            .OfType<string>()
            .ToList();
        if (notes.Count > 0)
        {
            told["note"] = string.Join(' ', notes);
        }

        if (operation.Of(MailStepState.Done) > 0)
        {
            told["undo"] = $"./undo {id}";
        }

        return told;
    }

    // How far it got, for whoever is told of it in a sentence. Null where every change was made.
    public static string? Told(MailOperation operation, string at)
    {
        var said = _states
            .Where(one => one.Means is not null && CountOf(operation, one.State) > 0)
            .Select(one => $"{CountOf(operation, one.State)} {one.Means}.")
            .Prepend(CountOf(operation, MailStepState.Waiting) is var left and > 0 ? $"{left} are still to go." : null)
            .Prepend(WhyOf(operation, at, MailNames.OperationOf(operation.Number)))
            .OfType<string>()
            .ToList();
        return said.Count == 0 ? null : string.Join(' ', said);
    }

    // One change to a line, so that a long one is read in pages.
    public static string File(
        MailOperation operation, IReadOnlyList<MailStep> steps, Func<int, string?> folder, string at, TimeZoneInfo zone)
    {
        var summary = Summary(operation, at, zone).ToJsonString(_indented);
        var changes = steps.Select(step => $"    {Changed(step, folder).ToJsonString(_plain)}");
        return $"{summary[..summary.LastIndexOf('}')].TrimEnd()},\n  \"changes\": [\n{string.Join(",\n", changes)}\n  ]\n}}\n";
    }

    // While it goes on, what it is asking for just now is to be done yet, as what comes after.
    private static int CountOf(MailOperation operation, MailStepState state) => (operation.EndedAt, state) switch
    {
        (null, MailStepState.Asked) => 0,
        (null, MailStepState.Waiting) => operation.Of(MailStepState.Waiting) + operation.Of(MailStepState.Asked),
        _ => operation.Of(state)
    };

    private static JsonObject Changed(MailStep step, Func<int, string?> folder)
    {
        string at(int number) => number == MailStep.AtTheTop ? TheTop : folder(number) ?? FolderNoLongerThere;

        var told = step.Of switch
        {
            MailAspect.Folder => new JsonObject { ["key"] = MailNames.KeyOf(step.Number), ["from"] = at(step.Was), ["to"] = at(step.Becomes) },
            MailAspect.Parent when step.Was == MailStep.NotMade => new JsonObject { ["folder"] = at(step.Number), ["made_in"] = at(step.Becomes) },
            MailAspect.Parent when step.Becomes == MailStep.NotMade =>
                new JsonObject { ["folder"] = at(step.Number), ["from"] = at(step.Was), ["to"] = "the deleted items" },
            MailAspect.Parent => new JsonObject { ["folder"] = at(step.Number), ["from"] = at(step.Was), ["to"] = at(step.Becomes) },
            MailAspect.Contact => OfContact(step),
            MailAspect.Name => new JsonObject { ["folder"] = at(step.Number), ["named"] = step.Names?.Was, ["renamed"] = step.Names?.Becomes },
            _ => new JsonObject
            {
                ["key"] = MailNames.KeyOf(step.Number),
                ["marked"] = MailMark.All.First(mark => mark.Of == step.Of && mark.IsSet == (step.Becomes != 0)).Name
            }
        };
        told["state"] = _states.First(one => one.State == step.State).Name;
        return told;
    }

    private static JsonObject OfContact(MailStep step)
    {
        var (was, becomes) = (kept(step.Contact?.Was), kept(step.Contact?.Becomes));
        var told = new JsonObject
        {
            ["contact"] = step.Number == 0 ? null : MailNames.ContactKeyOf(step.Number), ["name"] = ContactParts.LabelOf(becomes ?? was!)
        };
        if (was is not null && becomes is not null)
        {
            told["changed"] = new JsonArray(
            [
                .. ContactParts.All.Select(kind => kind.Name).Where(name => !was.Of(name).SequenceEqual(becomes.Of(name))).Select(name => (JsonNode)name)
            ]);
        }
        else
        {
            told[was is null ? "made" : "removed"] = true;
        }

        return told;

        static MailContact? kept(string? text) => text is null ? null : ContactFile.Kept(text);
    }

    private static string? WhyOf(MailOperation operation, string at, string id) => operation switch
    {
        { EndedAt: null } => $"It goes on by itself: {at}/{MailNames.OperationsName}/{id}.json says when it has ended.",
        { StoppedBy: MailStop.SignInEnded } =>
            "The mailbox's sign-in has ended, so the rest was not done: its person links it again under Mailboxes on their account page.",
        { StoppedBy: MailStop.ProviderAway } => "Whoever keeps the mailbox could not be reached, so the rest was not done: run it again later.",
        { StoppedBy: MailStop.ServerRestarted } => "The mail server started again meanwhile, so the rest was not done: run it again.",
        { StoppedBy: MailStop.Asked } => "It was stopped, so the rest was not done.",
        { StoppedBy: MailStop.Refused } =>
            "Whoever keeps the mailbox would not make the folder: its name may be taken there by now, or be none it accepts.",
        { StoppedBy: MailStop.Failed } => "Something went wrong here, so the rest was not done.",
        _ => null
    };

    private static string Written(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    private static readonly JsonSerializerOptions _plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonSerializerOptions _indented = new(_plain) { WriteIndented = true };
}