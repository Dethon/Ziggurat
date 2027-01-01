using System.Text.RegularExpressions;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Mail;
using Domain.Tools.FileSystem;
using Domain.Tools.Mail.Filing;

namespace Domain.Tools.Mail.Vfs;

// Many messages moved by one call, as one operation.
public sealed partial class MailFileSystem
{
    public override string MoveTable => MailTables.MessagesName;

    public override async Task<FsResult<FsMoveMatchingResult>> MoveMatchingAsync(
        string sourcePath, string destinationPath, MoveSelection which, bool createDirectories, CancellationToken ct)
    {
        if (!(await ResolveAsync(sourcePath, ct)).TryGetValue(out var node, out var refused))
        {
            return new FsResult<FsMoveMatchingResult>.Err(refused);
        }

        var (mailbox, within) = node switch
        {
            MailNode.Folders all => (all.Of, (MailPlace?)null),
            MailNode.Folder folder => (folder.Of, folder.Place),
            _ => (null, null)
        };
        if (mailbox is null)
        {
            return Fail<FsMoveMatchingResult>(ToolError.Codes.InvalidArgument,
                $"'{sourcePath}' is no mail folder, and messages alone are moved many at once.",
                $"Look in one, {MountPoint}/<mailbox>/{FoldersName}/<folder>, or in them all, {MountPoint}/<mailbox>/{FoldersName}.");
        }

        if (mailbox.Ended)
        {
            return SignInEnded<FsMoveMatchingResult>(mailbox);
        }

        if (FolderSegments(mailbox, destinationPath) is not { Length: > 0 } to)
        {
            return Invalid<FsMoveMatchingResult>(
                $"Messages go from one mail folder to another of their own mailbox: {MountPoint}/{mailbox.Directory}/{FoldersName}/<folder>.");
        }

        if (!(await LinkedAsync(ct)).TryGetValue(out var linked, out var none))
        {
            return new FsResult<FsMoveMatchingResult>.Err(none);
        }

        var tree = await TreeAsync(mailbox, ct);
        if (!(await ChosenAsync(mailbox, tree, within, sourcePath, which, ct)).TryGetValue(out var chosen, out var unread))
        {
            return new FsResult<FsMoveMatchingResult>.Err(unread);
        }

        var aside = MailStanding.Joined(
            LeftOutOf(chosen, "To take them, look in that folder."),
            MailStanding.Of(MountPoint, [(mailbox, tree)], linked.Troubles, await ZoneAsync(ct)));
        if (chosen.Messages.Count == 0)
        {
            return Fail<FsMoveMatchingResult>(ToolError.Codes.NotFound, $"No message in {MountPoint}/{sourcePath.Trim('/')} matches, so nothing was moved.",
                MailStanding.Joined(aside, which.Patterns.Count > 0 && !which.Patterns.Any(pattern => pattern.Contains('/', StringComparison.Ordinal))
                    ? "A pattern looks at what is directly there: with `**/` before it, in the folders in it too."
                    : null));
        }

        return (await LandingAsync(mailbox, to, createDirectories, ct)).TryGetValue(out var landing, out var nowhere)
            ? Beside(await FileAsync(mailbox, chosen.Messages, landing, aside, ct), mailbox, landing)
            : new FsResult<FsMoveMatchingResult>.Err(nowhere);
    }

    // The messages of a folder and those in it that match, newest first.
    private async Task<FsResult<Chosen>> ChosenAsync(
        IndexedMailbox mailbox, MailTree tree, MailPlace? within, string looked, MoveSelection which, CancellationToken ct)
    {
        var scopes = which.Patterns.Select(pattern => GlobPrologue(looked, pattern)).ToList();
        if (scopes.Select(scope => scope.TryGetValue(out _, out var invalid) ? null : invalid).OfType<ToolErrorResult>().FirstOrDefault() is { } wrong)
        {
            return new FsResult<Chosen>.Err(wrong);
        }

        var all = which.Where is { } condition
            ? await MatchingAsync(mailbox, condition, ct)
            : new Chosen([.. (await ContentsAsync(mailbox, ct)).Messages.OrderByDescending(message => message.ReceivedAt)]);
        if (all.Problem is { } problem)
        {
            return Invalid<Chosen>(problem);
        }

        var zone = await ZoneAsync(ct);
        var matches = scopes.Select(scope => scope.TryGetValue(out var read, out _) ? read.Matches : _ => false).ToList();
        try
        {
            return new FsResult<Chosen>.Ok(WithoutThoseLeftOut(all with { Messages = [.. all.Messages.Where(isThere)] }, tree, which.Where, within));
        }
        catch (RegexMatchTimeoutException)
        {
            return new FsResult<Chosen>.Err(GlobRegex.TimedOut(string.Join(", ", which.Patterns)));
        }

        // By its whole name, or by its key alone, as a path finds it.
        bool isThere(IndexedMessage message) =>
            tree.At(message.FolderId!.Value) is { } place
            && (within is null || place.Upwards.Any(one => one.Folder.Id == within.Folder.Id))
            && (matches.Count == 0 || new[] { MailNames.MessageSegment(message, zone, place.HoldsOwn), MailNames.KeyOf(message.Number) }
                .Any(name => matches.Any(match => match($"{mailbox.Directory}/{FoldersName}/{place.Path}/{name}"))));
    }

    private async Task<FsResult<FsMoveMatchingResult>> FileAsync(
        IndexedMailbox mailbox, IReadOnlyList<IndexedMessage> messages, Landing landing, string? aside, CancellationToken ct)
    {
        var place = landing.Place!;
        var steps = messages
            .Where(message => message.FolderId != place.Folder.Id)
            .Select(message => new MailStep(message.Number, MailAspect.Folder, message.FolderId!.Value, place.Folder.Id))
            .ToList();
        if (steps.Count == 0)
        {
            return new FsResult<FsMoveMatchingResult>.Ok(new FsMoveMatchingResult
            {
                Moved = 0, Failed = 0, Note = MailStanding.Joined("Every one of them is there already.", aside)
            });
        }

        var taken = steps.Take(filing.MostMessages).ToList();
        var operation = await filing.BeginAsync(_reader!, mailbox.Id, $"move to {place.Path}", taken, within: null, ct);
        return operation switch
        {
            null => Fail<FsMoveMatchingResult>(ToolError.Codes.NotFound, NoLongerLinked),
            { StoppedBy: MailStop.SignInEnded } when operation.Of(MailStepState.Done) == 0 => SignInEnded<FsMoveMatchingResult>(mailbox),
            { StoppedBy: not null } when operation.Of(MailStepState.Done) == 0 => Fail<FsMoveMatchingResult>(
                ToolError.Codes.TransientDependency, "Outlook could not be reached, so nothing was moved."),
            _ => new FsResult<FsMoveMatchingResult>.Ok(new FsMoveMatchingResult
            {
                Moved = operation.Of(MailStepState.Done),
                // While it goes on, what is to come has not failed.
                Failed = operation.EndedAt is null ? 0 : taken.Count - operation.Of(MailStepState.Done),
                Note = MailStanding.Joined(
                    OperationPage.Told(operation, $"{MountPoint}/{mailbox.Directory}"),
                    steps.Count > taken.Count ? $"{steps.Count - taken.Count} more match and were not taken: make the same call again for the next." : null,
                    aside,
                    DoneBy(mailbox, operation, landing))
            })
        };
    }
}