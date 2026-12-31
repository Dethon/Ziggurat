using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Mail;
using Domain.Tools.FileSystem;
using Domain.Tools.Mail.Drafting;
using Domain.Tools.Mail.Filing;
using Domain.Tools.Mail.Reading;

namespace Domain.Tools.Mail.Vfs;

// A draft sent by its own action file. Its person is asked each time, and shown the draft as it is where they keep their
// mail; the send carries a seal of what they were shown, and none goes without one or as another.
public sealed partial class MailFileSystem
{
    // More than anybody reads on a card, and enough that what is left out is no surprise.
    private const int MostShown = 20_000;

    private const string SendUsage =
        "./send\nSends this draft as it is now, with its files. Its person is shown it and asked each time, so there is nothing to ask "
        + "them before.";

    public override AskedEachTimePaths AskedEachTime { get; } = new([], [$"*/{DraftsName}/*/{MailNode.Send.Name}"]);

    public override string DescribePreview => "Say what sending a draft would send, and to whom, for the person who is asked about it.";

    public override async Task<FsResult<FsPreviewResult>> PreviewAsync(AskedCall call, CancellationToken ct)
    {
        if (call.Operation != AskedCall.Exec || !Sends(call.Command ?? "", out _))
        {
            return FsPreviewResult.NothingToAsk(call.Path);
        }

        if (!(await ResolveAsync(call.Path, ct)).TryGetValue(out var node, out var refused))
        {
            return new FsResult<FsPreviewResult>.Err(refused);
        }

        if (DraftOf(node) is not { } draft)
        {
            return FsPreviewResult.NothingToAsk(call.Path);
        }

        if (draft.Of.Ended)
        {
            return SignInEnded<FsPreviewResult>(draft.Of);
        }

        return await AskedAsync(draft.Of, $"Outlook could not be reached, so '{draft.Written!.Name}' could not be shown to its person, and was not sent.", async () =>
            await drafts.ToSendAsync(_reader!, draft.Of, draft.Written!, ct) switch
            {
                null => Gone<FsPreviewResult>(draft.It),
                { File: { To: null or { Count: 0 }, Cc: null or { Count: 0 }, Bcc: null or { Count: 0 } } } => Invalid<FsPreviewResult>(
                    $"'{draft.Written!.Name}' goes to nobody yet, so it was not sent: say to whom in its {DraftFile.Name}."),
                var what => new FsResult<FsPreviewResult>.Ok(new FsPreviewResult
                {
                    Path = call.Path, Asks = true, Agrees = what.Seal, Shows = await ShownAsync(draft, what, ct)
                })
            });
    }

    private static MailNode.Message? DraftOf(MailNode node) => node switch
    {
        MailNode.Message { Written: not null } draft => draft,
        MailNode.Send send => send.Holding,
        _ => null
    };

    // Whether a line on a draft sends it, or what it answers instead.
    private static bool Sends(string command, out Ran instead)
    {
        var line = ActionLine.Read(command);
        var name = line.Words is [var first, ..] ? WithoutDotSlash(first) : "";
        instead = line.Problem is { } unread ? Misused(unread)
            : name != MailNode.Send.Name ? new Ran(BareAction.NotFoundExit, "", BareAction.NotFound(name, [MailNode.Send.Name]))
            : line.Words.Any(word => word is "--help" or "-h") ? new Ran(0, SendUsage, "")
            : Misused($"./{MailNode.Send.Name} takes nothing more: what goes and to whom is in the draft.\n{SendUsage}");
        return line.Problem is null && name == MailNode.Send.Name && line.Words.Count == 1;
    }

    private async Task<Ran> RunSendAsync(MailNode.Message draft, string command, CancellationToken ct)
    {
        if (!Sends(command, out var instead))
        {
            return instead;
        }

        var name = draft.Written!.Name;
        if (_agreed is not { } seal)
        {
            return new Ran(1, "", $"'{name}' was not sent: its person was not asked. Run ./{MailNode.Send.Name} by itself with exec, with the draft's directory as "
                                  + "path, and they are.");
        }

        DraftSending sending;
        try
        {
            sending = await drafts.SendAsync(_reader!, draft.Of, draft.Written!, seal, ct);
        }
        catch (MailUnavailableException)
        {
            return new Ran(1, "", $"Outlook could not be reached, so '{name}' was not sent. It is where it was.");
        }
        catch (Exception ex) when (ex is MailboxRefusedException or NoMailboxException)
        {
            return new Ran(1, "", $"The sign-in of {MountPoint}/{draft.Of.Directory} has ended, so '{name}' was not sent. {WhereToLink}");
        }

        return sending.End switch
        {
            DraftEnd.Done => Told(new JsonObject
            {
                ["sent"] = name,
                ["message"] = MailNames.KeyOf(draft.It.Number),
                ["note"] = "It is among the sent items soon, by that key, and a draft no more."
            }),
            DraftEnd.Changed => new Ran(1, "",
                $"'{name}' was not sent: it was changed after its person was shown it, here or in Outlook, and they said yes to what it was. Read its "
                + $"{DraftFile.Name}; to send it as it is now, run ./{MailNode.Send.Name} again, and they are shown it again."),
            DraftEnd.Gone => new Ran(1, "", $"'{name}' is a draft no more: it was sent, or thrown away. Nothing was sent now."),
            DraftEnd.NotNow => new Ran(1, "",
                $"Outlook takes no more from this mailbox for now, so '{name}' was not sent. It is where it was: try again later."),
            DraftEnd.Unknown => new Ran(1, "",
                $"Outlook did not answer whether it sent '{name}', so it may have gone. Do not send it again unasked: tell its person, and look first "
                + $"whether {MailNames.KeyOf(draft.It.Number)} is among the sent items in a minute."),
            _ => new Ran(1, "", $"Outlook refuses to send '{name}'{(sending.Code is { } code ? $" ({code})" : "")}. Nothing was sent, and the draft is where it was.")
        };
    }

    // Every address before the name that goes with it, which is only what somebody called it.
    private async Task<CallPreview> ShownAsync(MailNode.Message draft, DraftToSend what, CancellationToken ct)
    {
        var zone = await ZoneAsync(ct);
        var answered = draft.Written!.Answers is { } number ? await index.MessageAsync(_reader!, draft.Of.Id, number, ct) : null;
        var pictures = what.Files.Count(file => file.IsInline);
        var text = what.File.Text;
        var kept = text.Length <= MostShown ? text.Length : char.IsHighSurrogate(text[MostShown - 1]) ? MostShown - 1 : MostShown;
        return new CallPreview(answered is null ? "Send this message?" : "Send this answer?",
        [
            .. new (string Name, string? Value)[]
            {
                ("From", draft.Of.Address),
                ("To", people(what.File.To)),
                ("Cc", people(what.File.Cc)),
                ("Bcc", people(what.File.Bcc)),
                ("Subject", what.File.Subject is { Length: > 0 } subject ? subject : "(none)"),
                ("Answers", answered is null ? null : $"{person(answered.FromAddress, answered.FromName)}, {at(answered.ReceivedAt)}"),
                ("Quotes", what.Quoted > 0 ? $"what it answers, under its text ({what.Quoted:N0} letters)" : null),
                ("Files", string.Join(", ", what.Files.Where(file => !file.IsInline)
                    .Select(file => $"{MessageText.OneLine(file.Name)} ({MailPages.SizeOf(file.Size)})")
                    .Concat(pictures > 0 ? [$"{pictures} shown in its text"] : []))),
                ("Tried before", draft.Written.TriedAt is { } tried ? $"{at(tried)}, and Outlook never said whether it went" : null)
            }.Where(fact => fact.Value is { Length: > 0 }).Select(fact => new CallPreviewFact(fact.Name, fact.Value!))
        ])
        { Text = kept == 0 ? "(it has no text)" : text[..kept], LeftOut = text.Length - kept };

        string at(DateTimeOffset moment) => TimeZoneInfo.ConvertTime(moment, zone).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);

        static string people(IReadOnlyList<MailAddress>? some) => string.Join(", ", (some ?? []).Select(one => person(one.Address, one.Name)));

        static string person(string address, string name) =>
            MessageText.OneLine(name) is { Length: > 0 } called && !called.Equals(address, StringComparison.OrdinalIgnoreCase) ? $"{address} ({called})" : address;
    }
}