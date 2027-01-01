using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Domain.Tools.FileSystem;

namespace Domain.Apps;

// One write as a check lists it, a page's (the check's report and an assertion's `apps.writes()`, both read off the
// apps server's own record, CheckRecord) or one a check's ask made nowhere (said beside its reply,
// AppAsks.MockedWritesData, then listed under that ask): its operation (a write of AppCalls.Operations, or Copy for an
// ask's), its paths by the arguments AppCalls.WriteTargets names, a run's words and how it ended, never a file's
// content or an edit's text; then either Mocked (the answer said it was made nowhere) or the envelope's code and
// message it was refused with.
public sealed record AppWriteEntry
{
    public required string Operation { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Path { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Destination { get; init; }

    // Which of what is in Path an ask's move of many took: by pattern, and by a condition on the mount's table.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Patterns { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Where { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Args { get; init; }

    // How a run ended: 0 for an action file there, 127 for one not there, as the real run would end.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ExitCode { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Mocked { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ErrorCode { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; init; }

    // A write as its arguments name it: its paths, and a run's words (null where they are no list of words).
    public static AppWriteEntry Asked(string operation, JsonObject? arguments)
    {
        var target = AppCalls.WriteTargets[operation];
        return new AppWriteEntry
        {
            Operation = operation,
            Path = Text(arguments, target.Path),
            Destination = target.Destination is { } destination ? Text(arguments, destination) : null,
            Args = operation == AppCalls.Operations.Run ? AppCalls.Words(arguments?[AppCalls.Arguments.Args]) : null
        };
    }

    // A file tool call a check's ask made nowhere (MockedCall) as the write it would have been, read off the tool's own
    // arguments, mocked; null for a tool that writes nothing (MockedWritesTests holds every write tool to a reading).
    public static AppWriteEntry? Of(MockedCall call) => call.Tool switch
    {
        VfsTextCreateTool.Name => MockedAt(AppCalls.Operations.Create, call),
        VfsTextEditTool.Name => MockedAt(AppCalls.Operations.Edit, call),
        VfsRemoveTool.Name => MockedAt(AppCalls.Operations.Remove, call),
        VfsMoveTool.Name => MockedAt(AppCalls.Operations.Move, call) is { } move
            ? move with { Patterns = AppCalls.Words(call.Arguments?["patterns"]) is { Count: > 0 } some ? some : null, Where = Text(call.Arguments, "where") }
            : null,
        VfsCopyTool.Name => MockedAt(AppCalls.Operations.Copy, call),
        VfsExecTool.Name => Text(call.Arguments, "command") is { } command && BareAction.Parse(command, quotedLineBreaks: true) is { } action
            ? new AppWriteEntry
            {
                Operation = AppCalls.Operations.Run,
                // By the directory the answer says it ran in: the call may have named the action's own path.
                Path = Text(call.Answer, "cwd") is { } cwd ? $"{cwd.TrimEnd('/')}/{action.Name}" : action.Name,
                Args = action.Args,
                ExitCode = ExitCodeOf(call.Answer),
                Mocked = true
            }
            : null,
        _ => null
    };

    // How a run ended, where its answer says it as a number.
    public static int? ExitCodeOf(JsonNode? answer) =>
        answer?["exitCode"] is JsonValue value && value.TryGetValue<int>(out var code) ? code : null;

    private static AppWriteEntry? MockedAt(string operation, MockedCall call) =>
        Asked(operation, call.Arguments) is { Path: not null } write ? write with { Mocked = true } : null;

    private static string? Text(JsonObject? arguments, string name) =>
        arguments?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}