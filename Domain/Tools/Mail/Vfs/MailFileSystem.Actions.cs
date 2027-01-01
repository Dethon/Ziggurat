using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Mail;
using Domain.Tools.FileSystem;
using Domain.Tools.Mail.Filing;

namespace Domain.Tools.Mail.Vfs;

// The action files of a mailbox's directory: many messages changed by one run, and put back by another.
public sealed partial class MailFileSystem
{
    private const string OperationEnding = ".json";
    private const string NoLongerLinked = "The mailbox is linked no more, so nothing was changed.";

    // How many of the messages a dry run shows.
    private const int Sample = 10;

    // How many folders a refusal names.
    private const int MostNamed = 40;

    private static readonly JsonSerializerOptions _answers =
        new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // What a condition that says nothing of where leaves out: thrown away, taken for junk, or not sent.
    private static readonly IReadOnlySet<MailFolderRole> _leftOut =
        new HashSet<MailFolderRole> { MailFolderRole.Deleted, MailFolderRole.Junk, MailFolderRole.Drafts, MailFolderRole.Outbox };

    [GeneratedRegex(@"\b(folders?|path|is_draft)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SaysWhere();

    private IReadOnlyList<MailAction> Actions => MailAction.All(filing.MostMessages, filing.Kept);

    public override async Task<FsResult<FsExecResult>> ExecAsync(string path, string command, int? timeoutSeconds, CancellationToken ct)
    {
        var began = Stopwatch.StartNew();
        if (!(await ResolveAsync(path, ct)).TryGetValue(out var node, out var refused))
        {
            return new FsResult<FsExecResult>.Err(refused);
        }

        if (!(await LinkedAsync(ct)).TryGetValue(out var linked, out var none))
        {
            return new FsResult<FsExecResult>.Err(none);
        }

        var (exit, output, error) = DraftOf(node) is { } draft ? await RunSendAsync(draft, command, ct)
            : node is MailNode.Mailbox or MailNode.Action && OfMailbox(node) is { } mailbox
                ? await RunAsync(mailbox, linked, command, timeoutSeconds is > 0 and var seconds ? TimeSpan.FromSeconds(seconds) : null, ct)
                : new Ran(BareAction.NotFoundExit, "",
                    $"There is no action here: they are in a mailbox's own directory, {string.Join(", ", linked.Mailboxes.Select(m => $"{MountPoint}/{m.Directory}"))}, "
                    + $"and ./{MailNode.Send.Name} in a draft's.");
        return new FsResult<FsExecResult>.Ok(new FsExecResult
        {
            Stdout = output,
            Stderr = error,
            ExitCode = exit,
            Truncated = false,
            TimedOut = false,
            DurationMs = began.ElapsedMilliseconds,
            Cwd = path
        });
    }

    private async Task<Ran> RunAsync(IndexedMailbox mailbox, Linked linked, string command, TimeSpan? within, CancellationToken ct)
    {
        var line = ActionLine.Read(command);
        if (line.Problem is { } unread)
        {
            return Misused(unread);
        }

        var name = line.Words is [var first, ..] ? WithoutDotSlash(first) : "";
        if (Actions.FirstOrDefault(one => one.Name == name) is not { } action)
        {
            return new Ran(BareAction.NotFoundExit, "", BareAction.NotFound(name, [.. Actions.Select(one => one.Name)]));
        }

        if (line.Words.Any(word => word is "--help" or "-h"))
        {
            return new Ran(0, action.Usage, "");
        }

        var (words, problem) = MailActionWords.Read(action, [.. line.Words.Skip(1)]);
        if (problem is not null)
        {
            return Misused($"{problem}\n{action.Usage}");
        }

        if (mailbox.Ended)
        {
            return new Ran(1, "", $"The sign-in of {MountPoint}/{mailbox.Directory} has ended, so nothing in it can be changed. {WhereToLink}");
        }

        return action.Name switch
        {
            MailAction.MoveName => await MoveManyAsync(mailbox, linked, action, words, within, ct),
            MailAction.MarkName => await MarkManyAsync(mailbox, linked, action, words, within, ct),
            MailAction.NewFolderName => await NewFolderAsync(mailbox, action, words, within, ct),
            _ => await UndoAsync(mailbox, action, words, within, ct)
        };
    }

    private async Task<Ran> MoveManyAsync(
        IndexedMailbox mailbox, Linked linked, MailAction action, MailActionWords words, TimeSpan? within, CancellationToken ct)
    {
        if (!words.Values.TryGetValue(MailAction.To, out var to))
        {
            return Misused($"Say where with --{MailAction.To}.\n{action.Usage}");
        }

        var tree = await TreeAsync(mailbox, ct);
        return FolderNamed(mailbox, tree, to) is { } place
            ? await ChangeManyAsync(
                mailbox, linked, tree, action, words, (MailAspect.Folder, place.Folder.Id), $"move to {place.Path}", within, ct)
            : Misused($"There is no mail folder '{to}'. {FoldersOf(tree)} Make one with ./{MailAction.NewFolderName}.");
    }

    private async Task<Ran> MarkManyAsync(
        IndexedMailbox mailbox, Linked linked, MailAction action, MailActionWords words, TimeSpan? within, CancellationToken ct) =>
        MailMark.All.Where(mark => words.Switches.Contains(mark.Name)).ToList() is [var mark]
            ? await ChangeManyAsync(
                mailbox, linked, await TreeAsync(mailbox, ct), action, words, (mark.Of, mark.IsSet ? 1 : 0), $"mark {mark.Name}", within, ct)
            : Misused($"Say one mark, and one only.\n{action.Usage}");

    private async Task<Ran> ChangeManyAsync(
        IndexedMailbox mailbox, Linked linked, MailTree tree, MailAction action, MailActionWords words, (MailAspect Of, int Becomes) wanted,
        string what, TimeSpan? within, CancellationToken ct)
    {
        var condition = words.Values.GetValueOrDefault(MailAction.Where);
        if (condition is null == words.Rest.Count is 0)
        {
            return Misused($"Name the messages by their keys, or by one --{MailAction.Where}, and not both.\n{action.Usage}");
        }

        var chosen = condition is null
            ? await NamedAsync(mailbox, words.Rest, ct)
            : await MatchingAsync(mailbox, tree, condition, ct);
        if (chosen.Problem is { } problem)
        {
            return Misused(problem);
        }

        var steps = chosen.Messages
            .Select(message => (It: message, Step: new MailStep(message.Number, wanted.Of, ValueOf(message, wanted.Of), wanted.Becomes)))
            .Where(one => one.Step.Was != one.Step.Becomes)
            .ToList();
        var taken = steps.Take(filing.MostMessages).ToList();
        var places = tree.Folders.ToDictionary(place => place.Folder.Id);
        var zone = await ZoneAsync(ct);
        var notes = MailStanding.Joined(
            chosen.LeftOut is { Count: > 0 } leftOut
                ? $"Left out: {string.Join(", ", leftOut.Select(one => $"{one.Count} in {one.Folder}"))}. Name `folder` in the condition to take them."
                : null,
            steps.Count == 0 && chosen.Messages.Count > 0 ? "Every one of them is so already." : null,
            MailStanding.Of(MountPoint, [(mailbox, tree)], linked.Troubles, zone));
        if (taken.Count == 0 || words.Switches.Contains(MailAction.DryRun))
        {
            return Told(new JsonObject
            {
                ["would"] = what,
                ["messages"] = taken.Count,
                ["more_match"] = steps.Count - taken.Count,
                ["from"] = new JsonObject(taken
                    .CountBy(one => places[one.It.FolderId!.Value].Path)
                    .OrderByDescending(from => from.Value)
                    .Select(from => KeyValuePair.Create(from.Key, (JsonNode?)from.Value))),
                ["first"] = new JsonArray([.. taken.Take(Sample).Select(one => (JsonNode)MailNames.MessageSegment(one.It, zone, places[one.It.FolderId!.Value].HoldsOwn))]),
                ["note"] = notes
            });
        }

        return await filing.BeginAsync(_reader!, mailbox.Id, what, [.. taken.Select(one => one.Step)], within, ct) is { } operation
            ? await ToldAsync(mailbox, operation, steps.Count - taken.Count, notes, ct)
            : new Ran(1, "", NoLongerLinked);
    }

    private async Task<Ran> UndoAsync(IndexedMailbox mailbox, MailAction action, MailActionWords words, TimeSpan? within, CancellationToken ct)
    {
        if (words.Rest.Count == 0)
        {
            return Misused(action.Usage);
        }

        var known = (await filing.OperationsAsync(_reader!, mailbox.Id, ct)).Select(operation => operation.Number).ToHashSet();
        var asked = words.Rest.Select(id => (Id: id, Number: OperationNamed(id))).DistinctBy(one => one.Number).ToList();
        if (asked.Where(one => one.Number is not { } number || !known.Contains(number)).Select(one => one.Id).ToList() is { Count: > 0 } unknown)
        {
            return Misused($"There is no operation {string.Join(", ", unknown)} here: those that can be undone are in "
                           + $"{MountPoint}/{mailbox.Directory}/{MailNames.OperationsName}/.");
        }

        return await filing.UndoAsync(_reader!, mailbox.Id, [.. asked.Select(one => one.Number!.Value)], within, ct) switch
        {
            MailUndoing.Begun(var operation) => await ToldAsync(mailbox, operation, left: 0, notes: null, ct),
            MailUndoing.NothingWasDone =>
                Told(new JsonObject { ["messages"] = 0, ["note"] = "Nothing of it was done, so there is nothing to put back." }),
            MailUndoing.NotRead => new Ran(1, "",
                "What is where in the mailbox could not be read in time, so nothing was put back: try again in a minute."),
            _ => new Ran(1, "", NoLongerLinked)
        };
    }

    private async Task<Ran> NewFolderAsync(
        IndexedMailbox mailbox, MailAction action, MailActionWords words, TimeSpan? within, CancellationToken ct)
    {
        if (words.Rest is not [var path] || UnderFolders(mailbox, path) is not { Length: > 0 } segments)
        {
            return Misused(action.Usage);
        }

        var tree = await TreeAsync(mailbox, ct);
        var (parent, named) = tree.Locate(segments);
        var names = segments[named..].Select(MailNames.FolderNameOf).ToList();
        if (names.Count == 0)
        {
            return new Ran(1, "", $"There is a mail folder {parent!.Path} already.");
        }

        if (names.FirstOrDefault(name => WhyNoName(name) is not null) is { } unusable)
        {
            return Misused(WhyNoName(unusable)!);
        }

        var whole = string.Join('/', names.Select(MailNames.FolderSegment).Prepend(parent?.Path).OfType<string>());
        return await filing.MakeFoldersAsync(
                _reader!, mailbox.Id, $"new folder {whole}", MailFolderSteps.NumberOf(parent), names, within, ct) is { } operation
            ? await ToldAsync(mailbox, operation, left: 0,
                operation.EndedAt is not null && operation.StoppedBy is null ? $"It is at {MountPoint}/{mailbox.Directory}/{FoldersName}/{whole}." : null, ct)
            : new Ran(1, "", NoLongerLinked);
    }

    private static string? WhyNoName(string name) => name switch
    {
        "" => "A mail folder needs a name that is more than spaces.",
        { Length: > MailFolderSteps.MostName } => $"A mail folder's name has {MailFolderSteps.MostName} characters at most.",
        _ => null
    };

    // By its id, or by the file that tells of it.
    private static int? OperationNamed(string id)
    {
        var name = id.TrimEnd('/').Split('/')[^1];
        return MailNames.OperationIn(name.EndsWith(OperationEnding, StringComparison.OrdinalIgnoreCase) ? name[..^OperationEnding.Length] : name);
    }

    private async Task<Ran> ToldAsync(IndexedMailbox mailbox, MailOperation operation, int left, string? notes, CancellationToken ct)
    {
        var told = OperationPage.Summary(operation, $"{MountPoint}/{mailbox.Directory}", await ZoneAsync(ct), left);
        if (notes is not null)
        {
            told["note"] = MailStanding.Joined(told["note"]?.GetValue<string>(), notes);
        }

        return Told(told, operation.StoppedBy is null ? 0 : 1);
    }

    // An operation as its file tells of it.
    private async Task<string> OperationAsync(MailNode.Operation operation, CancellationToken ct)
    {
        var places = (await TreeAsync(operation.Of, ct)).Folders.ToDictionary(place => place.Folder.Id, place => place.Path);
        return OperationPage.File(
            operation.It, await filing.StepsAsync(_reader!, operation.Of.Id, operation.It.Number, ct), places.GetValueOrDefault,
            $"{MountPoint}/{operation.Of.Directory}", await ZoneAsync(ct));
    }

    // The messages these name: by a key, or by a path that ends in one.
    private async Task<Chosen> NamedAsync(IndexedMailbox mailbox, IReadOnlyList<string> names, CancellationToken ct)
    {
        var asked = names.Select(name => (Name: name, Number: NumberNamed(mailbox, name))).ToList();
        if (asked.Where(one => one.Number is null).Select(one => one.Name).ToList() is { Count: > 0 } unread)
        {
            return new Chosen([]) { Problem = $"No message of this mailbox is named by {string.Join(", ", unread)}: a key is as ~k3f9." };
        }

        var found = (await index.NumberedAsync(_reader!, mailbox.Id, [.. asked.Select(one => one.Number!.Value).Distinct()], ct))
            .Where(message => message.FolderId is not null)
            .OrderByDescending(message => message.ReceivedAt)
            .ToList();
        return asked.Where(one => found.All(message => message.Number != one.Number)).Select(one => one.Name).ToList() is { Count: > 0 } missing
            ? new Chosen([]) { Problem = $"Not in the mailbox: {string.Join(", ", missing)}. Nothing was changed." }
            : new Chosen(found);
    }

    private static int? NumberNamed(IndexedMailbox mailbox, string name)
    {
        var segments = name.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var folders = Array.IndexOf(segments, FoldersName);
        return segments.Length == 0 || folders > 0 && !segments[folders - 1].Equals(mailbox.Directory, StringComparison.OrdinalIgnoreCase)
            ? null
            : MailNames.NumberIn(segments[^1]);
    }

    // The messages a condition is true of, newest first. It is answered as any statement is, over this mailbox alone, and of
    // its answer only keys are taken.
    private async Task<Chosen> MatchingAsync(IndexedMailbox mailbox, MailTree tree, string condition, CancellationToken ct)
    {
        var zone = await ZoneAsync(ct);
        var contents = await ContentsAsync(mailbox, ct);
        // On lines of its own, or a comment at its end would hide what closes it.
        var sql = $"select key from {MailTables.MessagesName} where (\n{condition}\n) order by received desc";
        if (!(await engine.QueryAsync(
                [MailTables.Messages([contents], MountPoint, zone), MailTables.Folders([contents], MountPoint)], zone, sql, int.MaxValue, ct))
            .TryGetValue(out var answer, out var error))
        {
            return new Chosen([]) { Problem = $"The condition could not be answered: {error.Message}\n{MountPoint}/{ReadmeName} explains every column." };
        }

        var known = contents.Messages.ToDictionary(message => message.Number);
        var places = tree.Folders.ToDictionary(place => place.Folder.Id);
        var found = answer.Rows
            .Select(row => row is [JsonValue key, ..] && key.TryGetValue<string>(out var written) ? MailNames.NumberIn(written) : null)
            .OfType<int>()
            .Distinct()
            .Where(known.ContainsKey)
            .Select(number => known[number])
            .ToLookup(message => !SaysWhere().IsMatch(condition)
                                 && _leftOut.Any(places[message.FolderId!.Value].IsWithin));
        return new Chosen([.. found[false]])
        {
            LeftOut = [.. found[true].CountBy(message => places[message.FolderId!.Value].Path).Select(folder => (folder.Key, folder.Value))]
        };
    }

    // The segments of a folder's path that stand under folders/, whether it is said from there, from the mailbox or whole.
    // Null for one of another mailbox.
    private static string[]? UnderFolders(IndexedMailbox mailbox, string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var folders = Array.IndexOf(segments, FoldersName);
        return folders < 0 ? segments
            : folders == 0 || segments[folders - 1].Equals(mailbox.Directory, StringComparison.OrdinalIgnoreCase) ? segments[(folders + 1)..]
            : path.StartsWith('/') ? null
            : segments;
    }

    private static MailPlace? FolderNamed(IndexedMailbox mailbox, MailTree tree, string name) =>
        UnderFolders(mailbox, name) is { } segments && tree.Locate(segments) is ({ } place, var named) && named == segments.Length
            ? place
            : null;

    private static string FoldersOf(MailTree tree) =>
        $"The folders are: {string.Join(", ", tree.Folders.Take(MostNamed).Select(place => place.Path))}"
        + (tree.Folders.Count > MostNamed ? $", and {tree.Folders.Count - MostNamed} more." : ".");

    private static int ValueOf(IndexedMessage message, MailAspect of) => of switch
    {
        MailAspect.Folder => message.FolderId!.Value,
        MailAspect.Read => message.IsRead ? 1 : 0,
        MailAspect.Flagged => message.IsFlagged ? 1 : 0,
        _ => throw new ArgumentOutOfRangeException(nameof(of), of, "Unknown aspect of a message")
    };

    private static Ran Misused(string why) => new(2, "", why);

    private static Ran Told(JsonObject answer, int exit = 0) => new(exit, answer.ToJsonString(_answers), "");

    private sealed record Ran(int Exit, string Output, string Error);

    // LeftOut: how many more of each folder the condition is true of.
    private sealed record Chosen(IReadOnlyList<IndexedMessage> Messages)
    {
        public IReadOnlyList<(string Folder, int Count)> LeftOut { get; init; } = [];
        public string? Problem { get; init; }
    }
}