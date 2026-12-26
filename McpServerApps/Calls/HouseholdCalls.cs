using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.Tools;
using Domain.Tools.FileSystem;
using McpServerApps.Checks;
using McpServerApps.Serving;
using McpServerApps.Settings;
using Microsoft.AspNetCore.Http;

namespace McpServerApps.Calls;

// A page's reads and writes of the household (POST /_vfs/<operation>), each handed to the agent with the reads and
// writes of the origin's own manifest (the served commit's, or the tree's on the preview) and the assertion the app
// session holds, renewed just now if it was due, or a check's call token, by which the agent makes a check's writes
// nowhere. What each operation may do is the agent's to judge.
public sealed class HouseholdCalls(AgentCalls agent, AppsSettings settings, TimeProvider clock) : IPageCallKind
{
    // One minute for a session's writes, whichever they are; its reads are not counted.
    private readonly SessionMinutes _writes = new(clock, settings.Writes.PerSessionPerMinute,
        OriginAnswer.Envelope(StatusCodes.Status429TooManyRequests, AppCalls.WritesCapped(settings.Writes.PerSessionPerMinute)));

    private static readonly OriginAnswer _malformed = OriginAnswer.Envelope(StatusCodes.Status400BadRequest,
        ToolError.Result(ToolError.Codes.InvalidArgument,
            $"A read's or a write's body is one JSON object of its arguments, at most {AppCalls.MaxArgumentBytes} bytes."));

    private static readonly JsonDocumentOptions _strict = new() { AllowDuplicateProperties = false };

    // What a write is answered while the author's published origin is open on an approval not read.
    private static readonly OriginAnswer _approvalUnreadable = OriginAnswer.Envelope(StatusCodes.Status503ServiceUnavailable,
        ToolError.TransientDependency(
            "Whether an owner approved this app's writes could not be checked just now, so nothing was written.",
            "Write again in a moment."));

    private static readonly OriginAnswer _approvalRefused = OriginAnswer.Envelope(StatusCodes.Status422UnprocessableEntity,
        ToolError.PermissionDenied(
            "Whether an owner approved this app's writes could not be read on this session, so nothing was written.",
            "Reload the app to sign in again; while it is shared it writes only what an owner approved."));

    IReadOnlyList<PageCall> IPageCallKind.Calls =>
        [.. AppCalls.Operations.Reads.Select(Read), .. AppCalls.Operations.Writes.Select(Write)];

    private PageCall Read(string operation) => new()
    {
        Path = $"{AppCalls.OriginPath}/{operation}",
        Kind = AppErrors.Kinds.Read,
        MaxBytes = AppCalls.MaxArgumentBytes,
        Shape = Arguments,
        Malformed = _malformed,
        Unchecked = Unchecked("reader", "nothing was read", "Read again in a moment."),
        Answer = (asked, ct) => ForwardedAsync(operation, asked, ct),
        Listed = (asked, answer) => answer is { Status: StatusCodes.Status422UnprocessableEntity, Refusal: var refused }
            ? [new RefusedRead(operation, PathOf(asked.Said as JsonObject), refused?.ErrorCode, refused?.Message)]
            : null
    };

    private PageCall Write(string operation) => new()
    {
        Path = $"{AppCalls.OriginPath}/{operation}",
        Kind = AppErrors.Kinds.Write,
        MaxBytes = AppCalls.MaxArgumentBytes,
        Shape = Arguments,
        Malformed = _malformed,
        Unchecked = Unchecked("writer", "nothing was written", "Write again in a moment."),
        Withheld = open => open.Approval switch
        {
            ApprovalReading.Unreadable => _approvalUnreadable,
            ApprovalReading.Refused => _approvalRefused,
            _ => null
        },
        Rate = _writes,
        Answer = (asked, ct) => ForwardedAsync(operation, asked, ct),
        Listed = (asked, answer) => Written(operation, asked, answer) is { } write ? [write] : null,
        Awaited = true
    };

    private static (OriginAnswer Viewer, OriginAnswer Access) Unchecked(string who, string nothing, string again)
    {
        return (told($"Who the {who} is could not be checked just now, so {nothing}."),
            told($"Whether this app is shared with the {who} could not be checked just now, so {nothing}."));

        OriginAnswer told(string what) =>
            OriginAnswer.Envelope(StatusCodes.Status503ServiceUnavailable, ToolError.TransientDependency(what, again));
    }

    private Task<OriginAnswer> ForwardedAsync(string operation, PageRequest asked, CancellationToken ct)
    {
        var (app, granted) = (asked.App, asked.Served.Manifest);
        var scope = new AppCallScope { Id = app.Id, Agent = app.BuildingAgent, Reads = granted.Reads, Writes = granted.Writes };
        return agent.CallAsync(operation, scope, (JsonObject)asked.Said!, asked.Session.Proof, ct);
    }

    // An argument named twice is refused here, not only when one is read.
    private static JsonObject? Arguments(byte[] body) => body.Length == 0 ? [] : Parsed(body, _strict) as JsonObject;

    // By whichever of a read's arguments names it.
    private static string? PathOf(JsonObject? arguments) =>
        new[] { AppCalls.Arguments.FilePath, AppCalls.Arguments.BasePath, AppCalls.Arguments.Path, AppCalls.Arguments.DirectoryPath }
            .Select(name => arguments?[name] is JsonValue value && value.TryGetValue<string>(out var path) ? path : null)
            .FirstOrDefault(path => path is not null);

    // A write's answer as the check lists it: under 400 a write answered (mocked where the answer says so); 400 to
    // 499 with the tools' envelope a write refused, its code and message as the taxonomy reads them (the rate's 429
    // too); anything else null, no write but a failed request. What it wrote is what was asked: its paths, and a
    // run's words, never a file's content or an edit's text.
    private static AppWriteEntry? Written(string operation, PageRequest asked, OriginAnswer answer)
    {
        var refused = answer.Status < 500 ? answer.Refusal : null;
        if (answer.Status >= 400 && refused is null)
        {
            return null;
        }

        var body = refused is null ? Parsed(answer.Body) : null;
        return AppWriteEntry.Asked(operation, asked.Said as JsonObject) with
        {
            ExitCode = operation == AppCalls.Operations.Run ? AppWriteEntry.ExitCodeOf(body) : null,
            Mocked = body is JsonObject answered && answered[WriteMock.MockedField] is JsonValue mocked
                     && mocked.TryGetValue<bool>(out var said) && said ? true : null,
            ErrorCode = refused?.ErrorCode,
            Message = refused?.Message
        };
    }

    private static JsonNode? Parsed(byte[] json, JsonDocumentOptions options = default)
    {
        try
        {
            return JsonNode.Parse(json, documentOptions: options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}