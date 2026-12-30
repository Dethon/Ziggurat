using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.Json;
using Domain.Security;
using Domain.Tools;
using Mcp.Hosting;
using McpServerApps.Background;
using McpServerApps.Calls;
using McpServerApps.Checks;
using McpServerApps.Serving;
using McpServerApps.Settings;
using McpServerApps.Store;
using Microsoft.AspNetCore.Http;

namespace McpServerApps.Asks;

// A built app's ask (POST /_ask): sent to the app's building agent as a turn on this server's own channel, answered by
// the instructions of the origin's own manifest — the served commit's, so an edit in the tree changes nothing a viewer
// sees until published; the preview the tree's — and acting for the viewer on their app session's `apps` assertion (a
// check's page: on the call token of the call that ran it, as its person), with the tools of that same manifest's
// `asks` servers, on its `model`. A schema the page sends is the turn's response format, and the reply's JSON
// the answer. An ask naming an earlier answer's conversation continues it, if this app and viewer opened it
// within the window (AskConversations), with that ask's own schema or none. Every ask sent counts toward
// the app's daily cap (AskCounts, AskCaps), and one past it is refused before anything is sent. The page
// waits on the whole reply; its giving up, or the wait running out, cancels the turn.
//
// An ask naming tools of the page's own is answered with each call the model makes of one, which the page carries out
// and answers (POST /_ask/result) for the next, until the turn ends (RunningAsks): one ask, counted once.
//
// The clock is the wait's alone: the inbox decides whether the agent is listening on the server's own, and
// a test moving this one must not make an agent polling in real time look gone.
public sealed class AgentAsks(
    RunningAsks running, AskConversations conversations, AskCaps caps, AskCounts counts, UploadStore uploads,
    IHouseholdConfiguration households, TimeProvider clock, AppsSettings settings) : IPageCallKind
{
    // What a form's part carries besides its bytes (its boundary and headers), generously.
    private const int PartOverhead = 1024;

    // The longest body an ask of MaxTextLength characters, a schema of MaxSchemaBytes and tools of MaxToolsBytes can
    // arrive as: JSON writes a character as six bytes at most (\uXXXX), those two are measured as written, and the object
    // around them, a conversation id among it, is small.
    private int MaxBodyBytes =>
        settings.Asks.MaxTextLength * 6 + settings.Asks.MaxSchemaBytes + settings.Asks.MaxToolsBytes + 1024;

    // A tool's answer and what names it.
    private const int MaxResultBodyBytes = AppAsks.MaxToolResultBytes + 1024;

    private static readonly (OriginAnswer Viewer, OriginAnswer Access) _unchecked =
        PageCall.Alike("nothing was asked", "Ask again in a moment.");

    // The longest form an ask with images can arrive as: that JSON, and each image at its bound.
    private long MaxFormBytes =>
        MaxBodyBytes + PartOverhead + settings.Asks.MaxImages * (settings.Asks.MaxImageBytes + PartOverhead);

    // Never counted a minute (its day is, AskCounts), and a check's is really asked: the agent mocks what its turn
    // writes. An ask may take a turn's length, so `apps.writes()` waits for none.
    IReadOnlyList<PageCall> IPageCallKind.Calls =>
    [
        new()
        {
            Path = AppAsks.OriginPath,
            Kind = AppErrors.Kinds.Ask,
            MaxBytes = MaxBodyBytes,
            Malformed = InvalidAsk($"An ask's body is one JSON object of at most {MaxBodyBytes} bytes."),
            Form = (MaxFormBytes, InvalidAsk(FormShape)),
            Unchecked = _unchecked,
            Answer = AskAsync,
            Listed = (asked, answer) => Failed(asked, answer) is { } failed ? [failed] : null
        },
        new()
        {
            Path = AppAsks.ResultPath,
            Kind = AppErrors.Kinds.Ask,
            MaxBytes = MaxResultBodyBytes,
            Shape = body => AppAskToolAnswer.Parse(body),
            Malformed = InvalidAsk($"{AppAskToolAnswer.Shape}, of at most {MaxResultBodyBytes} bytes."),
            Unchecked = _unchecked,
            Answer = AnsweredByThePageAsync,
            Listed = (asked, answer) => Failed(asked, answer) is { } failed ? [failed] : null
        },
        new()
        {
            Path = AppAsks.StopPath,
            // A check refusing asks starts none, so there is none to refuse giving up.
            Kind = null,
            MaxBytes = 1024,
            Shape = body => AppAskStop.Parse(body),
            Malformed = InvalidAsk("Giving an ask up is one JSON object, {\"turn\": \"...\"}."),
            Unchecked = _unchecked,
            Answer = StopAsync
        }
    ];

    private async Task<OriginAnswer> AskAsync(PageRequest asked, CancellationToken ct)
    {
        var (app, session, served) = (asked.App, asked.Session, asked.Served);

        // Who the agent is to believe it is for, and the household its cap is read on: the viewer's own `apps`
        // assertion; or a check's call token, never both.
        var (assertion, checkCall, household) = session.Proof switch
        {
            ViewerProof.Assertion { Token: var token } =>
                (token, null, CallHousehold.OfPerson(app.HouseholdId, token, households)),
            ViewerProof.CheckCall { Token: var token, Household: var proved } =>
                ((string?)null, token, (ICallHousehold)proved),
            _ => throw new InvalidOperationException("A session is proved by an assertion or a check's call token.")
        };

        // Each step below is its value or a refusal the page is told; the cast after each is that step's only
        // other outcome.
        if (await ReadAsync(asked, ct) is not var (body, sent))
        {
            return InvalidAsk(FormShape);
        }

        var parsed = AppAskRequest.Parse(body, new AppAskBounds(
            settings.Asks.MaxTextLength, settings.Asks.MaxSchemaBytes, settings.Asks.MaxTools, settings.Asks.MaxToolsBytes));
        if (parsed is AppAskRequestParse.Refused { Problem: var invalid })
        {
            return InvalidAsk(invalid);
        }

        var ask = ((AppAskRequestParse.Valid)parsed).Request;
        var judged = AppAskImages.Read(sent, settings.Asks.MaxImages, settings.Asks.MaxImageBytes, settings.Asks.ImageTypes);
        if (judged is AppAskImagesRead.Refused { Problem: var refusedImages })
        {
            return InvalidAsk(refusedImages);
        }

        var images = ((AppAskImagesRead.Valid)judged).Images;
        if (served.Manifest.Instructions is not { } path)
        {
            return OriginAnswer.Envelope(StatusCodes.Status422UnprocessableEntity, AppAsks.NoInstructions);
        }

        // Read at each ask: the preview's never went through a publish.
        var written = AppAsks.ReadInstructions(path, await served.RepositoryFileAsync(path, AppAsks.MaxInstructionsBytes + 1, ct));
        if (written is AppInstructionsRead.Refused { Problem: var unusable })
        {
            return OriginAnswer.Envelope(StatusCodes.Status422UnprocessableEntity, ToolError.PermissionDenied(
                $"This app cannot ask its assistant: {unusable}", "Fix app.json's instructions and publish."));
        }

        var instructions = ((AppInstructionsRead.Read)written).Text;

        // Counted before the conversation is looked at, so an ask past the cap opens none, and the table of
        // them grows no faster than the caps let; given back if the ask goes no further, since only an ask
        // sent is counted.
        var cap = await caps.LimitAsync(app, household, ct);
        if (cap is AskLimit.Unreadable)
        {
            return OriginAnswer.Envelope(StatusCodes.Status503ServiceUnavailable, AppAsks.CapUnreadable);
        }

        if (cap is AskLimit.Refused)
        {
            return OriginAnswer.Envelope(StatusCodes.Status422UnprocessableEntity, AppAsks.CapRefused);
        }

        var counting = await counts.TryCountAsync(app, ((AskLimit.Read)cap).Limit, ct);
        if (counting is AskCount.Capped { Limit: var reached, FreesAt: var freesAt })
        {
            return OriginAnswer.Json(StatusCodes.Status429TooManyRequests, AppAsks.Capped(reached, freesAt));
        }

        if (counting is AskCount.Gone)
        {
            return OriginAnswer.Envelope(StatusCodes.Status404NotFound, ToolError.Result(ToolError.Codes.NotFound,
                "This app was deleted, so nothing was asked."));
        }

        var counted = (AskCount.Counted)counting;
        var viewer = session.Person;
        // Last before the turn, since continuing a conversation starts its window again.
        string conversation;
        if (ask.Conversation is not { } named)
        {
            conversation = conversations.Open(app.Id, viewer, app.BuildingAgent);
        }
        else if (conversations.TryContinue(app.Id, viewer, app.BuildingAgent, named))
        {
            conversation = named;
        }
        else
        {
            await counts.ReleaseAsync(app, counted);
            return OriginAnswer.Envelope(StatusCodes.Status410Gone, AppAsks.ConversationExpired);
        }

        // Until the agent has it an ask has cost nothing: whatever kept it from being sent, neither the count, a
        // conversation opened for it nor its images are kept, so a page retrying while nobody listens, or while an
        // image cannot be kept, spends nothing and fills no table or volume.
        var attachments = new List<AttachmentReference>(images.Count);
        async Task neverSentAsync()
        {
            await counts.ReleaseAsync(app, counted);
            if (ask.Conversation is null)
            {
                conversations.Forget(conversation);
            }

            uploads.Remove(attachments);
        }

        // Kept for the app's household alone, under the conversation, and named on the message: the agent
        // fetches them on this channel for the turn's person, so a follow-up's history puts them back too. One at a
        // time, so the references keep the order the images were sent in.
        try
        {
            foreach (var image in images)
            {
                attachments.Add(await uploads.SaveForHouseholdAsync(
                    app.HouseholdId, conversation, image.FileName, image.MediaType, image.Bytes, ct));
            }
        }
        catch
        {
            await neverSentAsync();
            throw;
        }

        var started = running.Start(new ChannelMessageNotification
        {
            ConversationId = conversation,
            AgentId = app.BuildingAgent,
            Sender = viewer.UserId,
            // A label only: the agent believes the assertion, renewed with the session if it was due, or the
            // check's call token.
            Principal = new Principal(AppChannels.Apps, viewer.UserId, viewer),
            Assertion = assertion,
            CheckCallToken = checkCall,
            Content = ask.Text,
            Attachments = attachments.Count > 0 ? attachments : null,
            AppTurn = new AppTurn { AppId = app.Id, Instructions = instructions, Servers = served.Manifest.Asks, Tools = ask.Tools },
            ResponseFormat = ask.Schema is { } schema ? new ResponseFormat { Name = schema.Name, Schema = schema.Schema } : null,
            ConfigPatch = served.Manifest.Model is { } model ? new AgentConfigPatch { Model = model } : null,
            Timestamp = clock.GetUtcNow()
        }, new AskedFrom(session.Origin, viewer, conversation, ask.Schema is not null, Clipped(ask.Text)), clock);

        return await NextAsync(started, asked, neverSentAsync, ct);
    }

    // The page's answer to a call of a tool of its own, itself answered with what comes next.
    private async Task<OriginAnswer> AnsweredByThePageAsync(PageRequest asked, CancellationToken ct)
    {
        var answer = (AppAskToolAnswer)asked.Said!;
        var ask = running.Find(answer.Turn, asked.Session.Origin, asked.Session.Person);
        if (ask is null || !ask.TryAnswer(answer.Call, answer.Text))
        {
            return OriginAnswer.Envelope(StatusCodes.Status504GatewayTimeout, AppAsks.Over);
        }

        return await NextAsync(ask, asked, () => Task.CompletedTask, ct) with { Asked = ask.From.Text };
    }

    // Answered alike whether there was one to stop: what the page wants is that there is none.
    private Task<OriginAnswer> StopAsync(PageRequest asked, CancellationToken ct)
    {
        running.Find((string)asked.Said!, asked.Session.Origin, asked.Session.Person)?.End();
        return Task.FromResult(OriginAnswer.Empty(StatusCodes.Status204NoContent));
    }

    // The model's next call for the page to carry out, or what its turn came to. No wait goes past a check's end, when
    // its call token is good no longer.
    private async Task<OriginAnswer> NextAsync(RunningAsk ask, PageRequest asked, Func<Task> neverSentAsync, CancellationToken ct)
    {
        TimeSpan within(TimeSpan most) => asked.Session.Proof is ViewerProof.CheckCall
            ? Min(most, asked.Session.ExpiresAt - clock.GetUtcNow())
            : most;

        var wait = within(settings.Asks.Timeout);
        var step = await ask.NextAsync(wait, within(settings.Asks.ToolTimeout), ct);
        if (step is AskStep.Called called)
        {
            return Answered(new AppAskCall
            {
                Conversation = ask.From.Conversation,
                Turn = ask.Key,
                Call = new AppAskCalled(called.Id, called.Tool, called.Arguments)
            });
        }

        var reply = ((AskStep.Ended)step).Reply;
        if (reply is TurnReply.NotListening)
        {
            await neverSentAsync();
        }

        ct.ThrowIfCancellationRequested();
        return AnswerOf(reply, ask.From, wait, asked.Check);
    }

    private static OriginAnswer AnswerOf(TurnReply reply, AskedFrom from, TimeSpan wait, CheckRecord.Viewport? check)
    {
        // What a check's ask wrote nowhere rides the preview's answer alone, as `reply` and `failure` do: only a
        // check mocks, and a published viewer may be anyone of the household.
        var (conversation, preview) = (from.Conversation, from.Origin.Preview);
        var askWrites = AppAsks.MockedWritesIn(reply.Data);
        var mocked = preview && askWrites.Count > 0 ? askWrites : null;
        var answered = reply switch
        {
            TurnReply.Answered { Text: var answer } when !from.HasSchema =>
                Answered(new AppAskAnswer { Conversation = conversation, Text = answer, MockedWrites = mocked }),
            TurnReply.Answered { Text: var answer } => AppAsks.ReadReply(answer) switch
            {
                AppAskReplyRead.Parsed { Value: var value } =>
                    Answered(new AppAskAnswer { Conversation = conversation, Value = value, MockedWrites = mocked }),
                // Only the preview's: no one but its author opens it, and the published origin's viewers may be
                // anyone of the household, the reply written for them.
                _ => OriginAnswer.Json(StatusCodes.Status422UnprocessableEntity,
                    AppAsks.WithMockedWrites(AppAsks.InvalidReply(preview ? answer : null), askWrites, preview))
            },
            // AgentTurns logged the agent's own words; the page is told only what a refusal says, but for the
            // preview, which its author alone opens, so a check can say why a turn failed.
            TurnReply.Failed { Reason: var reason } =>
                OriginAnswer.Json(StatusCodes.Status422UnprocessableEntity,
                    AppAsks.WithMockedWrites(AppAsks.Failed(reason, preview), askWrites, preview)),
            TurnReply.Unanswered => OriginAnswer.Json(StatusCodes.Status422UnprocessableEntity,
                AppAsks.WithMockedWrites(AppAsks.Unanswered.ToNode(), askWrites, preview)),
            TurnReply.NotListening => OriginAnswer.Envelope(StatusCodes.Status503ServiceUnavailable, AppAsks.NotListening),
            TurnReply.TimedOut => OriginAnswer.Envelope(StatusCodes.Status504GatewayTimeout, AppAsks.TimedOut(wait)),
            _ => throw new InvalidOperationException($"A turn's reply is answered, failed, unanswered, unheard or timed out: {reply}.")
        };
        // What its turn wrote nowhere, as the agent said it, is listed whatever the page is told.
        if (askWrites.Count > 0)
        {
            check?.Keep(new CheckAskWrites(answered.Status, from.Text, askWrites));
        }

        return answered;
    }

    private string FormShape =>
        $"An ask with images is a form of one {AppAsks.AskField} field, the ask's JSON, and at most "
        + $"{settings.Asks.MaxImages} {AppAsks.FilesField} of at most {settings.Asks.MaxImageBytes} bytes each.";

    // An ask is its JSON, as a body of its own or, carrying images, as the one field of a form beside them
    // (AppAsks.AskField, FilesField). A form naming anything else is refused (null) rather than read as though it
    // had not.
    private static async Task<(byte[] Json, IReadOnlyList<AppAskUpload> Uploads)?> ReadAsync(PageRequest asked, CancellationToken ct)
    {
        if (asked.Form is not { } form)
        {
            return (asked.Body, []);
        }

        if (form.Count != 1 || form[AppAsks.AskField] is not [{ } json] || form.Files.Any(f => f.Name != AppAsks.FilesField))
        {
            return null;
        }

        // One at a time: every part reads from the one buffered body.
        var images = new List<AppAskUpload>(form.Files.Count);
        foreach (var file in form.Files)
        {
            await using var stream = file.OpenReadStream();
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct);
            images.Add(new AppAskUpload(file.FileName, buffer.ToArray()));
        }

        return (Encoding.UTF8.GetBytes(json), images);
    }

    // An ask a check lists failed, however it did: the page may well have shown it as a sentence.
    private static FailedAsk? Failed(PageRequest asked, OriginAnswer answer)
    {
        if (answer.Refusal is not { } failed)
        {
            return null;
        }

        var body = JsonNode.Parse(answer.Body);
        return new FailedAsk(answer.Status, answer.Asked ?? Clipped(TextOf(asked)), failed.ErrorCode, failed.Message, failed.Hint,
            body?[AppAsks.ReplyField]?.GetValue<string>(), body?[AppAsks.FailureField]?.GetValue<string>());
    }

    // As it was sent, whether or not it was an ask.
    private static string? TextOf(PageRequest asked)
    {
        try
        {
            using var ask = JsonDocument.Parse(HalfCharacters.Replaced(
                asked.Form is { } form ? form[AppAsks.AskField].ToString() : Encoding.UTF8.GetString(asked.Body)));
            return ask.RootElement.ValueKind == JsonValueKind.Object && ask.RootElement.TryGetProperty(_textField, out var text)
                   && text.ValueKind == JsonValueKind.String
                ? text.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // AppAskRequest's wire name.
    private static readonly string _textField = JsonNamingPolicy.CamelCase.ConvertName(nameof(AppAskRequest.Text));

    private const int MaxListedText = 200;

    private static string? Clipped(string? text) => text is { Length: > MaxListedText } ? $"{text[..MaxListedText]}…" : text;

    private static TimeSpan Min(TimeSpan one, TimeSpan other) => one <= other ? one : other;

    private static OriginAnswer Answered<T>(T answer) =>
        new(StatusCodes.Status200OK, "application/json; charset=utf-8", JsonSerializer.SerializeToUtf8Bytes(answer, JsonSerializerOptions.Web));

    private static OriginAnswer InvalidAsk(string problem) =>
        OriginAnswer.Envelope(StatusCodes.Status400BadRequest, ToolError.Result(ToolError.Codes.InvalidArgument, problem));
}