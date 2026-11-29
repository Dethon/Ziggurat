using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.Tools.FileSystem.Bridge;
using Microsoft.Extensions.AI;

namespace Domain.Tools.FileSystem;

// A turn whose file tools write nowhere, and the calls it made that way: each file tool call of the turn runs under
// a WriteMock of its own (Carried, the one wrapper every file tool is offered through), and a call that judged a
// write and answered a success is kept here, its tool, its arguments and its answer, for whoever made the turn to
// say back (a check's ask: AppWriteEntry.Of). Made by the turn's maker and carried on the turn's own run options,
// then on each call's own arguments (ToolApprovalChatClient), never ambient: no other turn, and no worker, sees it.
public sealed class MockedWrites
{
    // The one key it rides under, on the turn's chat options and then on each call's own arguments.
    public const string Key = "MockedWrites";

    private readonly ConcurrentQueue<MockedCall> _calls = new();

    public static MockedWrites? Of(ChatOptions? options) =>
        options?.AdditionalProperties?.GetValueOrDefault(Key) as MockedWrites;

    public static MockedWrites? Of(AIFunctionArguments? arguments) =>
        arguments?.Context?.TryGetValue(Key, out var mocked) == true ? mocked as MockedWrites : null;

    // What was mocked since the last ask, in the order the calls returned: each is handed out once.
    public IReadOnlyList<MockedCall> Drain()
    {
        var drained = new List<MockedCall>();
        while (_calls.TryDequeue(out var call))
        {
            drained.Add(call);
        }

        return drained;
    }

    // A file tool as a turn's session offers it: as it is, unless the call carries the turn's MockedWrites, when it
    // runs under a WriteMock of its own over the session's mounts and its answer is the mock's.
    public static AIFunction Carried(AIFunction tool, IVirtualFileSystemRegistry registry) => new MockingFunction(tool, registry);

    private void Add(MockedCall call) => _calls.Enqueue(call);

    private sealed class MockingFunction(AIFunction inner, IVirtualFileSystemRegistry registry) : DelegatingAIFunction(inner)
    {
        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            if (Of(arguments) is not { } turn)
            {
                return await base.InvokeCoreAsync(arguments, cancellationToken);
            }

            var mock = new WriteMock(registry.GetMounts(), VfsBridgeSettings.DefaultMaxFileBytes);
            arguments.Context![WriteMock.ContextKey] = mock;
            var result = await base.InvokeCoreAsync(arguments, cancellationToken);
            if (!mock.Judged || Node(result) is not JsonObject answered || mock.Answered(answered)[WriteMock.MockedField] is null)
            {
                return result;
            }

            turn.Add(new MockedCall(
                Name[(Name.LastIndexOf("__", StringComparison.Ordinal) + 2)..],
                new JsonObject(arguments.Select(a => KeyValuePair.Create(a.Key, JsonSerializer.SerializeToNode(a.Value)))),
                answered));
            // Answered as the tool's own answers reach the tool loop, a JSON element.
            return JsonSerializer.SerializeToElement(answered);
        }

        private static JsonNode? Node(object? result) => result switch
        {
            JsonNode node => node,
            JsonElement element => JsonNode.Parse(element.GetRawText()),
            null => null,
            _ => JsonSerializer.SerializeToNode(result)
        };
    }
}

// One file tool call a turn made nowhere: the tool's leaf name, its arguments as the model wrote them and the answer
// it was given, `mocked: true` on it.
public sealed record MockedCall(string Tool, JsonObject Arguments, JsonObject Answer);